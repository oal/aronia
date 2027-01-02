using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Aronia.Content;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

[McpTool("list_tree", Assistant = true, Title = "List the page tree", Description = "A site's page tree as the shared drafts (or a changeset) have it, depth first: each page's id, title, type, status, URL, parent, depth and whether it has children. Start from root (a page's id) and keep depth small (0: one level); page on with cursor (the next of the answer). Use it to find where a page sits or what is under it before moving or creating pages.")]
[Operation("sites.tree", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "A site's page tree as the shared drafts (or a changeset) have it, depth first, a page at a time: published, changed and unpublished pages alike, each with its title, type, status per locale and whether it has children. Paged with next; the cost is the page's, never the tree's.")]
[HttpEndpoint("GET", "sites/{site}/tree")]
[OperationExample("The site's top level", """{ "site": "main", "depth": 0 }""")]
[OperationExample("Below a page, two levels", """{ "site": "main", "root": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "depth": 2, "limit": 50 }""")]
[OperationExample("As a changeset has it, titles in nb", """{ "site": "docs", "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "locale": "nb" }""")]
[OperationReasons(NotFoundReason.Site, NotFoundReason.Entry, NotFoundReason.Changeset, UsageReason.BadInput, UsageReason.BadCursor)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GetSiteTree : IOperation<SiteTree>, IValidatableOperation
{
    public const int MaxDepth = 64;

    /// <summary>The most children <see cref="Count"/> counts to: beyond it the answer says there are more.</summary>
    public const int MaxCount = 5000;

    public required string Site { get; init; }

    /// <summary>The page to start from (depth 0); without it, the site's top-level pages are depth 0.</summary>
    public Guid? Root { get; init; }

    /// <summary>How deep to go below depth 0: 0 to 64 (the default: all of it).</summary>
    public int? Depth { get; init; }

    /// <summary>The changeset whose view to read; the shared drafts' when left out.</summary>
    public Guid? Changeset { get; init; }

    /// <summary>The locale titles and statuses are read in (the site's default when left out or not the page's, else the first locale the page has).</summary>
    public string? Locale { get; init; }

    /// <summary>Pages per page: 1 to 200, default 50.</summary>
    [System.ComponentModel.DataAnnotations.Range(1, 200)]
    public int? Limit { get; init; }

    /// <summary>The <c>next</c> of the previous page.</summary>
    public string? Cursor { get; init; }

    /// <summary>Also count the root's children in the view (without a root, the site's top-level pages), up to 5000, as <c>childCount</c>.</summary>
    public bool? Count { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        if (Depth is < 0 or > MaxDepth)
        {
            yield return new ProblemError("/depth", "badInput", $"between 0 and {MaxDepth}");
        }
        if (Limit is < 1 or > 200)
        {
            yield return new ProblemError("/limit", "badInput", "between 1 and 200");
        }
    }
}

/// <summary>A page of a site's tree in depth-first order; <see cref="Next"/> continues it (null on the last page).</summary>
public sealed record SiteTree(string Site, Guid? Changeset, IReadOnlyList<SiteTreeNode> Items, string? Next)
{
    /// <summary>How many children the walk's root has in the view (the site's top-level pages without a root); only when <c>count</c> asked for it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TreeChildCount? ChildCount { get; init; }
}

/// <summary>A count of a page's children: exact, or the most that is counted to with <see cref="More"/> true.</summary>
public sealed record TreeChildCount(int Count, bool More);

/// <summary>
/// A page in the tree: its summary in the view (as entries.find reports one: title, status, each locale's status), where
/// it sits (<see cref="Depth"/> from the walk's start, <see cref="Parent"/>), whether it has children, and whether the
/// view's changeset moves or creates it there (<see cref="Moved"/>), and its live edit leases.
/// </summary>
public sealed record SiteTreeNode(
    Guid Id,
    string Type,
    string? Locale,
    string? Title,
    EntryStatus Status,
    IReadOnlyList<EntryLocaleStatus> Statuses,
    IReadOnlyList<string> Locales,
    Guid? Parent,
    string? Url,
    DateTimeOffset UpdatedAt,
    int Depth,
    bool HasChildren,
    bool Moved)
{
    /// <summary>Its live edit leases in every layer (who has a form open on it).</summary>
    public IReadOnlyList<EntryLease> Leases { get; init; } = [];

    /// <summary>
    /// <c>shared</c> when a changeset's view reads the page from its shared draft (never published, and the changeset
    /// holds no draft of it), as <c>entries.find</c>'s summaries do; null otherwise.
    /// </summary>
    [System.ComponentModel.DataAnnotations.AllowedValues("shared", null)]
    public string? Layer { get; init; }

    /// <summary>
    /// Who may read the page once the view publishes (docs/spec/09-security.md#visibility-m20): its own visibility as the
    /// view has it, its type's minimum and its parent's in the view, as requirements that must all hold (each a list of
    /// names, one of which admits a reader); empty for public. A page under a section a changeset makes members-only shows
    /// it in that changeset's view.
    /// </summary>
    public IReadOnlyList<IReadOnlyList<string>> EffectiveVisibility { get; init; } = [];

    /// <summary>The entry's own visibility as the view has it; null when it is public.</summary>
    public IReadOnlyList<string>? Visibility { get; init; }

    /// <summary>True when the view's changeset changes the page's own visibility (like <see cref="SiteTreeNode.Moved"/>).</summary>
    public bool VisibilityChanged { get; init; }

    /// <summary>
    /// What the reader's grants let it do with the page where the view has it (M21-B), as <c>entries.get</c>'s
    /// <c>sys.rights</c>: only for an actor with a limited grant, left out otherwise.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public EntryRights? Rights { get; init; }
}

/// <summary>
/// sites.tree (docs/spec/06-api.md#searching-entries-and-the-authoring-tree): a depth-first walk over the authoring structure. The shared drafts'
/// structure is the published placements plus the pages without one (not yet published, or unpublished) under the parent
/// their shared draft names, among their placed siblings by their draft sort keys (entry_find_keys' tree_parent and
/// tree_key; a page without a key goes after its keyed siblings); a changeset's view moves the pages
/// its moves and creates name (read once: they are the changeset's, not the tree's). Each step reads one sibling range
/// (two index ranges cut at the page size) and probes that batch's pages for children at once (so a leaf isn't asked for
/// its children), so a page costs a few statements per parent it passes through plus its depth, never the tree's size.
/// The cursor is the last page's path from depth 0.
/// </summary>
internal sealed class GetSiteTreeHandler : IOperationHandler<GetSiteTree, SiteTree>
{
    public async ValueTask<SiteTree> Handle(GetSiteTree op, OperationContext ctx, CancellationToken ct)
    {
        var site = (ctx.Actor.ReadsSite(op.Site) ? ctx.Schema.FindSite(op.Site) : null) ?? throw Fail.NotFound(NotFoundReason.Site, $"There is no site '{op.Site}'.",
            $"The sites are: {ctx.SiteIds}.");
        if (op.Locale is { } wanted && !site.Locales.Contains(wanted))
        {
            throw Fail.Usage(UsageReason.BadInput, $"The site '{site.Id}' has no locale '{wanted}'.", $"Its locales are: {string.Join(", ", site.Locales)}.",
                [new ProblemError("/locale", "badInput", "not a locale of the site")]);
        }
        Guid? layer = null;
        if (op.Changeset is { } changesetId)
        {
            layer = (await ChangesetRules.GetAsync(ctx, changesetId, ct).ConfigureAwait(false)).Id;
        }
        var limit = op.Limit ?? 50;
        var maxDepth = op.Depth ?? GetSiteTree.MaxDepth;

        // The changeset's moves and creates: where its view puts those pages (ADR-free: the changeset's own size).
        var overrides = new Dictionary<Guid, (Guid? Parent, TreeChildRow Row)>();
        if (layer is { } changeset)
        {
            var structural = (await ctx.Content.GetChangesAsync(changeset, ct).ConfigureAwait(false))
                .Where(c => c.Kind is ChangeKinds.Move or ChangeKinds.Create).ToList();
            var rows = await EntryLoader.SummaryInputsAsync(ctx, [.. structural.Select(c => c.EntryId).Distinct()], ct).ConfigureAwait(false);
            foreach (var change in structural.OrderBy(c => c.Kind == ChangeKinds.Move))
            {
                if (!rows.TryGetValue(change.EntryId, out var input) || input.Entry.SiteId != site.Id || input.Entry.Lifecycle != "active"
                    || ctx.Schema.FindType(input.Entry.Type)?.IsTreePage != true)
                {
                    continue;
                }
                var parent = Guid.TryParse((string?)change.Payload["parent"], out var p) ? p : (Guid?)null;
                var row = (string?)change.Payload["sortKey"] is { } sortKey ? new TreeChildRow(0, sortKey, change.EntryId)
                    : new TreeChildRow(1, (string?)change.Payload["order"] ?? "", change.EntryId);
                overrides[change.EntryId] = (parent, row);
            }
        }
        var excluded = overrides.Keys.ToList();
        var overrideParents = overrides.Values.Select(o => o.Parent).OfType<Guid>().ToHashSet();
        // Pages known to have no children: each batch of siblings is probed once, so the walk doesn't ask a leaf for its
        // children (a statement per leaf: a page of 200 leaves took 200 statements).
        var childless = new HashSet<Guid>();

        // Each parent's children, a batch at a time, in sibling order (the store's ranges and the overrides merged).
        var batches = new Dictionary<Guid, (List<TreeChildRow> Rows, bool Complete)>();
        async ValueTask<TreeChildRow?> NextAsync(Guid? parent, TreeChildRow? after, int want)
        {
            var key = parent ?? Guid.Empty;
            if (batches.TryGetValue(key, out var batch))
            {
                var cached = batch.Rows.FirstOrDefault(r => after is null || r.CompareTo(after) > 0);
                if (cached is not null || batch.Complete)
                {
                    return cached;
                }
            }
            var size = Math.Max(want, 1);
            var stored = await ctx.Content.GetTreeChildrenAsync(site.Id, parent, after, excluded, size, ct).ConfigureAwait(false);
            var merged = stored.Rows
                .Concat(overrides.Values.Where(o => o.Parent == parent).Select(o => o.Row))
                .Where(r => after is null || r.CompareTo(after) > 0)
                .Order()
                .ToList();
            // The store cut each range at the size: past the size'th row, a range may hold rows the merge didn't see.
            var complete = stored.Complete;
            var kept = complete ? merged : merged.Take(size).ToList();
            batches[key] = (kept, complete);
            if (kept.Count > 0)
            {
                var withChildren = await ctx.Content.GetTreeParentsAsync(site.Id, [.. kept.Select(r => r.EntryId)], excluded, ct).ConfigureAwait(false);
                childless.UnionWith(kept.Select(r => r.EntryId).Where(id => !withChildren.Contains(id) && !overrideParents.Contains(id)));
            }
            return kept.FirstOrDefault();
        }

        var fingerprint = Fingerprint(site.Id, layer, op.Root, maxDepth);
        var stack = new List<(TreeChildRow Row, int Depth)>();
        // A child already on the walk's path is above itself: the view has a loop of parents (a changeset's move against a
        // later publish), which the walk steps over, so it never goes round the loop.
        async ValueTask<TreeChildRow?> NextOffPathAsync(Guid? parent, TreeChildRow? after, int want)
        {
            var next = await NextAsync(parent, after, want).ConfigureAwait(false);
            while (next is not null && stack.Any(s => s.Row.EntryId == next.EntryId))
            {
                next = await NextAsync(parent, next, want).ConfigureAwait(false);
            }
            return next;
        }
        var emitted = new List<(TreeChildRow Row, int Depth, Guid? Parent)>();
        IReadOnlyList<TreeChildRow>? nextPath = null;
        void Emit(TreeChildRow row, int depth)
        {
            var parent = stack.Count > 0 ? stack[^1].Row.EntryId : (Guid?)null;
            stack.Add((row, depth));
            emitted.Add((row, depth, parent));
            if (emitted.Count == limit)
            {
                nextPath = [.. stack.Select(s => s.Row)];
            }
        }

        if (op.Root is { } rootId)
        {
            var root = await EntryLoader.LoadAsync(ctx, new EntryRef(rootId), lockEntry: false, ct, layer: layer).ConfigureAwait(false);
            if (root.Entry.SiteId != site.Id || !root.Type.IsTreePage)
            {
                throw Fail.NotFound(NotFoundReason.Entry, $"The entry '{rootId}' isn't a page in the tree of the site '{site.Id}'.");
            }
        }
        if (op.Cursor is { } cursor)
        {
            var path = DecodeCursor(cursor, fingerprint);
            for (var i = 0; i < path.Count; i++)
            {
                stack.Add((path[i], i));
            }
        }
        else if (op.Root is { } start)
        {
            Emit(new TreeChildRow(0, "", start), 0);
        }
        else if (await NextAsync(null, null, limit + 1).ConfigureAwait(false) is { } first)
        {
            Emit(first, 0);
        }

        while (emitted.Count <= limit && stack.Count > 0)
        {
            var (top, depth) = stack[^1];
            if (depth < maxDepth && !childless.Contains(top.EntryId) && await NextOffPathAsync(top.EntryId, null, limit + 1 - emitted.Count).ConfigureAwait(false) is { } child)
            {
                Emit(child, depth + 1);
                continue;
            }
            var found = false;
            while (stack.Count > 0)
            {
                var (current, level) = stack[^1];
                stack.RemoveAt(stack.Count - 1);
                if (op.Root is not null && stack.Count == 0)
                {
                    break; // the root's siblings aren't part of the walk
                }
                var parent = stack.Count > 0 ? stack[^1].Row.EntryId : (Guid?)null;
                if (await NextOffPathAsync(parent, current, limit + 1 - emitted.Count).ConfigureAwait(false) is { } sibling)
                {
                    Emit(sibling, level);
                    found = true;
                    break;
                }
            }
            if (!found)
            {
                break;
            }
        }
        var more = emitted.Count > limit;
        var page = emitted.Take(limit).ToList();

        // The page's pages in bulk, their children probed once (a few statements for the page).
        var ids = page.Select(n => n.Row.EntryId).ToList();
        var inputs = await EntryLoader.SummaryInputsAsync(ctx, ids, ct).ConfigureAwait(false);
        // A page's address in the view: the layer's draft route where its drafts give it one (a page never published, a
        // slug changed, a move), else its published route; the address its preview opens at. In a changeset's view a page
        // read from its shared draft (never published, no draft in the changeset) takes the shared draft's route when the
        // changeset gives it none: both layers in one statement, the changeset's first.
        var layers = layer is { } own ? new[] { own, ChangesetRules.SharedLayer } : [ChangesetRules.SharedLayer];
        var drafted = (await ctx.Content.GetCanonicalDraftRoutesAsync(layers, ids, ct).ConfigureAwait(false))
            .Where(r => r.SiteId == site.Id)
            .ToLookup(r => r.EntryId);
        var published = (await ctx.Content.GetCanonicalRoutesAsync(ids, ct).ConfigureAwait(false)).ToLookup(r => r.EntryId);
        List<RouteRow> RoutesOf(Guid id, bool shared)
        {
            // Only a page the view reads from its shared draft takes the shared draft's routes; any other keeps the
            // changeset's (or its published ones).
            var own = drafted[id].Where(d => shared || layer is null || d.LayerId == layer)
                .Select(r => new RouteRow(r.SiteId, r.Locale, r.Path, r.EntryId, RouteRow.Canonical, r.CreatedAt)).ToList();
            return [.. own, .. published[id].Where(p => !own.Any(d => d.Locale == p.Locale && d.SiteId == p.SiteId))];
        }
        var unprobed = ids.Where(id => !childless.Contains(id) && !batches.ContainsKey(id)).ToList();
        var parents = unprobed.Count == 0 ? new HashSet<Guid>() : await ctx.Content.GetTreeParentsAsync(site.Id, unprobed, excluded, ct).ConfigureAwait(false);
        var leases = await EditLeases.LoadAsync(ctx, ids, ct).ConfigureAwait(false);
        // Each page's effective visibility in the view: its parent's first (the walk emits parents before children); a
        // parent above the page (a root, a cursor's path) is read with its own ancestors: those of its placement together,
        // drafted ones a statement each.
        var viewVisibility = new Dictionary<Guid, string>();
        var readAbove = new Dictionary<Guid, EntryInputs>();
        async ValueTask<string?> ViewVisibilityAsync(Guid id)
        {
            var climbed = new List<(Guid Id, LoadedEntry Entry)>();
            // A loop of parents the view has (a changeset's move against a later publish) ends where it meets itself, as if
            // the page had nothing above it.
            var met = new HashSet<Guid>();
            string? above = null;
            Guid? next = id;
            while (next is { } at && !viewVisibility.TryGetValue(at, out above) && met.Add(at))
            {
                if (!readAbove.TryGetValue(at, out var input))
                {
                    if (!(await EntryLoader.SummaryInputsAsync(ctx, [at], ct).ConfigureAwait(false)).TryGetValue(at, out input))
                    {
                        break;
                    }
                }
                var entry = FindEntriesHandler.LoadForSummaryWithLayer(ctx, input, layer).Layer;
                climbed.Add((at, entry));
                next = !entry.Type.IsTreePage ? null : overrides.TryGetValue(at, out var moved) ? moved.Parent : entry.CurrentParent;
                if (next is { } parentId && !readAbove.ContainsKey(parentId) && entry.Placement?.Ancestors is { Count: > 1 } ancestors && ancestors.Contains(parentId))
                {
                    foreach (var (ancestor, read) in await EntryLoader.SummaryInputsAsync(ctx,
                        [.. ancestors.Where(a => !viewVisibility.ContainsKey(a) && !readAbove.ContainsKey(a))], ct).ConfigureAwait(false))
                    {
                        readAbove[ancestor] = read;
                    }
                }
            }
            for (var i = climbed.Count - 1; i >= 0; i--)
            {
                viewVisibility[climbed[i].Id] = above = Visibilities.Effective(climbed[i].Entry.Type, climbed[i].Entry.Visibility, above).Encoded;
            }
            return above;
        }
        var items = new List<SiteTreeNode>();
        var chains = new Dictionary<Guid, IReadOnlyList<Guid>>();
        var reads = new ChainReads(ctx);
        foreach (var (row, depth, parent) in page)
        {
            if (!inputs.TryGetValue(row.EntryId, out var input))
            {
                continue;
            }
            var (shown, shared, loaded) = FindEntriesHandler.LoadForSummaryWithLayer(ctx, input, layer);
            var locale = FindEntriesHandler.LocaleFor(ctx, shown, op.Locale ?? site.DefaultLocale);
            var summary = FindEntriesHandler.Summarize(ctx, shown, locale, RoutesOf(row.EntryId, shared));
            var hasChildren = parents.Contains(row.EntryId) || overrideParents.Contains(row.EntryId)
                || (batches.TryGetValue(row.EntryId, out var children) && children.Rows.Count > 0);
            if (parent is { } placedUnder && !viewVisibility.ContainsKey(row.EntryId))
            {
                // The walk's parent is the view's: say so before the page's own is computed.
                await ViewVisibilityAsync(placedUnder).ConfigureAwait(false);
            }
            var effective = viewVisibility.TryGetValue(row.EntryId, out var known) ? known
                : Visibilities.Effective(loaded.Type, loaded.Visibility, parent is { } up ? viewVisibility.GetValueOrDefault(up)
                    : depth == 0 && op.Root is not null && loaded.CurrentParent is { } rootParent ? await ViewVisibilityAsync(rootParent).ConfigureAwait(false) : null).Encoded;
            viewVisibility[row.EntryId] = effective;
            items.Add(new SiteTreeNode(summary.Id, summary.Type, summary.Locale, summary.Title, summary.Status, summary.Statuses, summary.Locales,
                depth == 0 && op.Root is not null ? loaded.CurrentParent : parent, summary.Url, summary.UpdatedAt, depth, hasChildren, overrides.ContainsKey(row.EntryId))
            {
                Leases = [.. leases[row.EntryId]],
                Layer = shared ? FindEntriesHandler.SharedLayerName : null,
                EffectiveVisibility = VisibilityRule.Parse(effective).Requirements,
                Visibility = VisibilityRule.Parse(loaded.Visibility) is { IsPublic: false } ownRule ? ownRule.ToNames() : null,
                VisibilityChanged = loaded.VisibilityChange is { } change && change != loaded.Entry.Visibility,
                Rights = await EntryLimits.RightsAsync(ctx, loaded, summary.Locale, ct, chains, reads).ConfigureAwait(false),
            });
        }
        return new SiteTree(site.Id, layer, items, more && nextPath is not null ? EncodeCursor(nextPath, fingerprint) : null)
        {
            ChildCount = op.Count == true ? await CountAsync().ConfigureAwait(false) : null,
        };

        // What the walk would list under its root: the stored children the changeset leaves there, and those it puts there.
        async ValueTask<TreeChildCount> CountAsync()
        {
            var placed = overrides.Count(o => o.Value.Parent == op.Root && o.Key != op.Root);
            var children = placed + await ctx.Content.CountTreeChildrenAsync(site.Id, op.Root, excluded, GetSiteTree.MaxCount + 1, ct).ConfigureAwait(false);
            return new TreeChildCount(Math.Min(children, GetSiteTree.MaxCount), children > GetSiteTree.MaxCount);
        }
    }

    private static string Fingerprint(string site, Guid? layer, Guid? root, int depth) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"tree|{site}|{layer}|{root}|{depth.ToString(CultureInfo.InvariantCulture)}")))[..16];

    // A cursor: base64url of "{fingerprint}/{group}.{key, base64url}.{id}/…", the last page's path from depth 0.
    private static string EncodeCursor(IReadOnlyList<TreeChildRow> path, string fingerprint) =>
        Base64Url(Encoding.UTF8.GetBytes(fingerprint + string.Concat(path.Select(r =>
            $"/{r.Group.ToString(CultureInfo.InvariantCulture)}.{Base64Url(Encoding.UTF8.GetBytes(r.Key))}.{r.EntryId:N}"))));

    private static List<TreeChildRow> DecodeCursor(string cursor, string fingerprint)
    {
        try
        {
            var segments = Encoding.UTF8.GetString(FromBase64Url(cursor)).Split('/');
            if (segments[0] != fingerprint || segments.Length < 2 || segments.Length > GetSiteTree.MaxDepth + 2)
            {
                throw new FormatException("another walk's cursor");
            }
            return [.. segments.Skip(1).Select(s =>
            {
                var parts = s.Split('.');
                var group = int.Parse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture);
                return parts.Length == 3 && group is >= 0 and <= 3
                    ? new TreeChildRow(group, Encoding.UTF8.GetString(FromBase64Url(parts[1])), Guid.ParseExact(parts[2], "N"))
                    : throw new FormatException("a malformed step");
            })];
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException or IndexOutOfRangeException)
        {
            throw Fail.Usage(UsageReason.BadCursor, "'cursor' isn't a cursor sites.tree gave out for this site, root, depth and changeset.",
                "Pass the 'next' of the previous page, unchanged, with the same site, root, depth and changeset.",
                [new ProblemError("/cursor", "badCursor", "not a cursor of this walk")]);
        }
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string text)
    {
        var base64 = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '='));
    }
}
