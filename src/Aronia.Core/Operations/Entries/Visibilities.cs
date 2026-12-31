using Aronia.Content;
using Aronia.Events;
using Aronia.Json;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// Effective visibility (docs/spec/09-security.md#visibility-m20, ADR 0032): an entry's own visibility, its type's minimum
/// and, for a placed tree page, its parent's effective visibility; a reader must be admitted by each. Publishing writes
/// it (<see cref="Publisher"/>) and recomputes a page's placed subtree when the page's own changes or it moves
/// (<see cref="CascadeAsync"/>), as it recomputes paths.
/// </summary>
internal static class Visibilities
{
    /// <summary>The effective visibility of an entry of <paramref name="type"/> with its own visibility, under a parent's (a placed tree page's), if any.</summary>
    public static VisibilityRule Effective(ContentTypeSchema? type, string own, string? parentEffective) =>
        VisibilityRule.Parse(own).And(type?.MinimumVisibility ?? VisibilityRule.Public).And(VisibilityRule.Parse(parentEffective));

    /// <summary>The same for an entry of which only the type's key is read: it may be one only the applied model has.</summary>
    public static VisibilityRule Effective(ContentSchema schema, string type, string own, string? parentEffective) =>
        VisibilityRule.Parse(own).And(schema.MinimumVisibilityOf(type)).And(VisibilityRule.Parse(parentEffective));

    /// <summary>
    /// The effective visibility each entry will have once a schema plan is applied: its own (renamed by the plan's groups),
    /// its type's minimum in the code's model and, for a placed tree page, its parent's the same way. Reads each entry and
    /// its placed ancestors once (<see cref="IContentStore.GetVisibilitySourcesAsync"/>).
    /// </summary>
    public static async ValueTask<Dictionary<Guid, VisibilityRule>> PlanEffectiveAsync(OperationContext ctx, SchemaPlan plan, ContentSchema code,
        IReadOnlyDictionary<string, string> typeRenames, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }
        var renames = SchemaPlanner.GroupRenames(plan.Steps);
        var rows = (await ctx.Content.GetVisibilitySourcesAsync(ids, ct).ConfigureAwait(false))
            .ToDictionary(r => r.Entry, r => (r.Type, r.Visibility, r.ParentId));
        var computed = new Dictionary<Guid, VisibilityRule>();
        foreach (var id in ids)
        {
            Effective(id);
        }
        return computed;

        VisibilityRule Effective(Guid id)
        {
            if (computed.TryGetValue(id, out var known))
            {
                return known;
            }
            var path = new List<(Guid Id, string Type, string Visibility)>();
            var seen = new HashSet<Guid>();
            var current = id;
            VisibilityRule above;
            while (true)
            {
                if (computed.TryGetValue(current, out var ready))
                {
                    above = ready;
                    break;
                }
                if (!rows.TryGetValue(current, out var row) || !seen.Add(current))
                {
                    above = VisibilityRule.Public;
                    break;
                }
                path.Add((current, row.Type, row.Visibility));
                var type = code.FindType(typeRenames.GetValueOrDefault(row.Type, row.Type));
                if (type is { IsTreePage: true } && row.ParentId is { } parent)
                {
                    current = parent;
                    continue;
                }
                above = VisibilityRule.Public;
                break;
            }
            for (var i = path.Count - 1; i >= 0; i--)
            {
                var (node, storedType, own) = path[i];
                var type = code.FindType(typeRenames.GetValueOrDefault(storedType, storedType));
                var rule = VisibilityRule.Parse(own).Rename(renames);
                above = Visibilities.Effective(type, rule.Encoded, above.Encoded);
                computed[node] = above;
            }
            return computed.GetValueOrDefault(id) ?? VisibilityRule.Public;
        }
    }

    /// <summary>
    /// The cache tags a visibility change purges: the entry's, its type's listings, for a routed page (a tree page, a
    /// pattern-routed or mounted one) the routes and trees, and the entries whose published values reference it
    /// (<paramref name="referrers"/>: their responses show its stub, or <c>null</c> for it). Listings, routes and trees are
    /// those of its site (every site for a shared entry), in each locale that reads one of <paramref name="locales"/>,
    /// itself or as a fallback.
    /// </summary>
    public static List<string> Tags(ContentSchema schema, Guid entry, string type, string? site, bool routed, IEnumerable<string> locales, IEnumerable<Guid>? referrers = null)
    {
        var tags = new List<string> { $"e:{entry}" };
        var live = locales.ToHashSet(StringComparer.Ordinal);
        foreach (var (id, locale) in schema.Sites.Where(s => site is null || s.Id == site)
            .SelectMany(s => s.Locales.Where(l => schema.ReadingChain(s, l).Any(live.Contains)).Select(l => (s.Id, l))))
        {
            tags.Add($"l:{id}:{type}:{locale}");
            if (routed)
            {
                tags.Add($"r:{id}:{locale}");
            }
        }
        tags.AddRange((referrers ?? []).Where(id => id != entry).Distinct().Order().Select(id => $"e:{id}"));
        return tags;
    }

    /// <summary>The entries whose published values reference each of <paramref name="entries"/>, with their sites (null for a shared referrer).</summary>
    public static async ValueTask<ILookup<Guid, (Guid Entry, string? Site)>> ReferrersAsync(OperationContext ctx, IReadOnlyCollection<Guid> entries, CancellationToken ct)
    {
        if (entries.Count == 0)
        {
            return Array.Empty<(Guid, Guid, string?)>().ToLookup(r => r.Item1, r => (r.Item2, r.Item3));
        }
        var rows = await ctx.Content.GetPublishedReferencesToAsync(entries, ct).ConfigureAwait(false);
        var sites = await ctx.Content.GetEntrySitesAsync([.. rows.Select(r => r.FromEntryId).Distinct()], ct).ConfigureAwait(false);
        return rows.ToLookup(r => r.ToEntryId, r => (r.FromEntryId, sites.GetValueOrDefault(r.FromEntryId)));
    }

    /// <summary>The event a visibility change publishes (its own, or its effective one); <paramref name="previous"/> is the effective one it was published with before, if it ever was.</summary>
    public static void Emit(OperationContext ctx, Guid entry, string type, string? site, Guid? changesetId, string own, string effective, string? previous, IReadOnlyList<string> tags) =>
        ctx.Emit(EventTypes.EntryVisibilityChanged, entry, changesetId,
            new EntryVisibilityChangedPayload(type, site, VisibilityRule.Parse(own).ToNames(), VisibilityRule.Parse(effective).Requirements,
                previous is null ? null : VisibilityRule.Parse(previous).Requirements),
            AroniaJson.Context.EntryVisibilityChangedPayload, tags);

    /// <summary>
    /// Recomputes the effective visibility of the placed descendants of <paramref name="roots"/> (pages whose effective
    /// visibility the publish changed), given what is known now (<paramref name="known"/>: the publish's own entries,
    /// which it wrote and which are skipped), writes the ones that change, and announces each. Returns them, with the
    /// cache tags their events carry (a changeset's publish carries them on its own event too). The descendants were
    /// locked before the publish's first write (<see cref="Publisher.LockSubtreesAsync"/>).
    /// </summary>
    public static async ValueTask<(IReadOnlyList<Guid> Changed, IReadOnlyList<string> Tags)> CascadeAsync(OperationContext ctx, IReadOnlyCollection<Guid> roots,
        IDictionary<Guid, string> known, IReadOnlySet<Guid> written, string? site, Guid? changesetId, CancellationToken ct)
    {
        if (roots.Count == 0)
        {
            return ([], []);
        }
        var rows = await ctx.Content.GetVisibilityTreeAsync(roots, ct).ConfigureAwait(false);
        var changed = new List<(Guid Entry, string Visibility)>();
        var events = new List<VisibilityTreeRow>();
        foreach (var row in rows)
        {
            if (written.Contains(row.EntryId))
            {
                continue;
            }
            var parent = row.ParentId is { } p && known.TryGetValue(p, out var stored) ? stored : null;
            var effective = Effective(ctx.Schema, row.Type, row.Visibility, parent).Encoded;
            known[row.EntryId] = effective;
            if (effective != row.EffectiveVisibility)
            {
                changed.Add((row.EntryId, effective));
                events.Add(row);
            }
        }
        await ctx.Content.SetEffectiveVisibilityAsync(changed, ct).ConfigureAwait(false);
        var referrers = await ReferrersAsync(ctx, [.. events.Select(e => e.EntryId)], ct).ConfigureAwait(false);
        var locales = site is not null ? ctx.Schema.FindSite(site)?.Locales ?? [] : [];
        var all = new List<string>();
        foreach (var row in events)
        {
            var rowReferrers = referrers[row.EntryId].ToList();
            var tags = Tags(ctx.Schema, row.EntryId, row.Type, site, routed: true, locales, rowReferrers.Select(r => r.Entry));
            tags = [.. Publishing.WithBudgetTag(ctx.Schema, tags, site is null ? null : [site], allSites: site is null || rowReferrers.Any(r => r.Site is null))];
            Emit(ctx, row.EntryId, row.Type, site, changesetId, row.Visibility, known[row.EntryId], row.EffectiveVisibility, tags);
            all.AddRange(tags);
        }
        return ([.. changed.Select(c => c.Entry)], [.. all.Distinct(StringComparer.Ordinal)]);
    }

    /// <summary>
    /// The pages whose effective visibility a change makes (docs/spec/09-security.md#visibility-m20): the entry, from its
    /// own visibility under <paramref name="parentBefore"/> to <paramref name="ownAfter"/> under
    /// <paramref name="parentAfter"/> (a tree page's parents, read as published), and its placed subtree as publishing will
    /// recompute it, each before (as stored) and after. A visibility change and a move both report it; what a confirm
    /// token binds to (observed under <c>visibility:{entry}</c>).
    /// </summary>
    public static async ValueTask<VisibilityInfo> AffectedAsync(OperationContext ctx, LoadedEntry loaded, string ownBefore, Guid? parentBefore, VisibilityRule ownAfter,
        Guid? parentAfter, CancellationToken ct)
    {
        var entry = loaded.Entry;
        var tree = loaded.Type.IsTreePage;
        var parents = tree ? new[] { parentBefore, parentAfter }.OfType<Guid>().Distinct().ToList() : [];
        var effective = parents.Count > 0 ? await ctx.Content.GetEffectiveVisibilitiesAsync(parents, ct).ConfigureAwait(false) : new Dictionary<Guid, string>();
        if (tree && loaded.Layer is { } layer && parentAfter is { } target)
        {
            // The new parent may be created in this changeset: its stored effective visibility isn't what the
            // changeset's own creates, moves and visibility changes give it.
            effective = new Dictionary<Guid, string>(effective) { [target] = await EffectiveInLayerAsync(ctx, layer, target, ct).ConfigureAwait(false) };
        }
        string? ParentOf(Guid? parent) => tree && parent is { } id ? effective.GetValueOrDefault(id) : null;
        var before = Effective(loaded.Type, ownBefore, ParentOf(parentBefore));
        var after = Effective(loaded.Type, ownAfter.Encoded, ParentOf(parentAfter));
        var pages = new List<VisibilityPage>();
        if (before != after)
        {
            pages.Add(new VisibilityPage(entry.Id, before.Requirements, after.Requirements, after.Widens(before)));
        }
        if (tree && before != after)
        {
            // The placed subtree, as publishing will recompute it (parents first).
            var known = new Dictionary<Guid, (VisibilityRule Before, VisibilityRule After)> { [entry.Id] = (VisibilityRule.Parse(entry.EffectiveVisibility), after) };
            foreach (var row in await ctx.Content.GetVisibilityTreeAsync([entry.Id], ct).ConfigureAwait(false))
            {
                var stored = VisibilityRule.Parse(row.EffectiveVisibility);
                var above = row.ParentId is { } p && known.TryGetValue(p, out var k) ? k.After : null;
                var computed = Effective(ctx.Schema, row.Type, row.Visibility, above?.Encoded);
                known[row.EntryId] = (stored, computed);
                if (computed != stored)
                {
                    pages.Add(new VisibilityPage(row.EntryId, stored.Requirements, computed.Requirements, computed.Widens(stored)));
                }
            }
        }
        ctx.Observe($"visibility:{entry.Id}", string.Join(";", pages.Select(p => $"{p.Entry}:{Text(p.Before)}>{Text(p.After)}")) + "|" + ownAfter.Encoded);
        return new VisibilityInfo(VisibilityRule.Parse(ownBefore).ToNames(), ownAfter.ToNames(), pages.Any(p => p.Widens), [.. pages.Take(MaxListedPages)], pages.Count);
    }

    /// <summary>
    /// The effective visibility <paramref name="page"/> will have in <paramref name="layer"/>: climb with a loop through
    /// pages created in that changeset (the changeset's tree, each one's recorded visibility), stop at the first page
    /// outside it and combine back down. Reads the changeset's changes once and the chain's entry rows in one query.
    /// </summary>
    private static async ValueTask<string> EffectiveInLayerAsync(OperationContext ctx, Guid layer, Guid page, CancellationToken ct)
    {
        var changes = await ctx.Content.GetChangesAsync(layer, ct).ConfigureAwait(false);
        var parents = MoveEntryHandler.LayerParents(changes);
        var recorded = new Dictionary<Guid, string>();
        foreach (var change in changes)
        {
            if (change.Kind == Changesets.ChangeKinds.Visibility && (string?)change.Payload["visibility"] is { } visibility)
            {
                recorded[change.EntryId] = VisibilityRule.Parse(visibility).Encoded;
            }
        }
        var chain = new List<Guid>();
        var seen = new HashSet<Guid>();
        for (Guid? up = page; up is { } id && seen.Add(id);)
        {
            chain.Add(id);
            up = parents.GetValueOrDefault(id);
        }
        var rows = (await ctx.Content.GetEntriesAsync(chain, ct).ConfigureAwait(false)).ToDictionary(r => r.Id);
        var created = new List<(string Type, string Own)>();
        Guid? above = null;
        foreach (var id in chain)
        {
            if (!rows.TryGetValue(id, out var row) || row.CreatedIn != layer)
            {
                above = id;
                break;
            }
            created.Add((row.Type, recorded.GetValueOrDefault(id) ?? row.Visibility));
            above = parents.GetValueOrDefault(id);
        }
        var effective = above is { } outer
            ? (await ctx.Content.GetEffectiveVisibilitiesAsync([outer], ct).ConfigureAwait(false)).GetValueOrDefault(outer)
            : null;
        for (var i = created.Count - 1; i >= 0; i--)
        {
            effective = Effective(ctx.Schema, created[i].Type, created[i].Own, effective).Encoded;
        }
        return effective ?? "";
    }

    /// <summary>How many pages a visibility change's result lists (it says how many there are).</summary>
    public const int MaxListedPages = 100;

    private static string Text(IReadOnlyList<IReadOnlyList<string>> requirements) => string.Join("&", requirements.Select(r => string.Join("|", r)));

    /// <summary>
    /// Making content more public needs <c>content.visibility</c>, however it comes about (a visibility change, a move into
    /// a more public section, a changeset whose recorded value has become wider than what is published, a sync): refused
    /// for an actor without it. Asked where the widening is known, since what an operation's input implies can't say it.
    /// </summary>
    public static void RequirePermissionToWiden(OperationContext ctx, string what, int pages)
    {
        if (ctx.Actor.HasPermission(Access.Permissions.ContentVisibility))
        {
            return;
        }
        throw Fail.Refused(RefusedReason.MissingPermission,
            $"{what} lets more readers read {(pages == 1 ? "1 page" : $"{pages} pages")}, which needs the permission '{Access.Permissions.ContentVisibility}'; " +
            $"{ctx.Actor.Name ?? ctx.Actor.Id} doesn't have it{(ctx.Actor.TokenId is null ? "" : " with this token")}.",
            "Ask someone with content.visibility (an editor) to make the change, or leave the pages as narrow as they are. Don't try to reach the same result another way.");
    }
}
