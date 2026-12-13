using Aronia.Content;
using Aronia.Events;
using Aronia.Json;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// Effective visibility (docs/spec/09-security.md#visibility, ADR 0032): an entry's own visibility, its type's minimum
/// and, for a placed tree page, its parent's effective visibility; a reader must be admitted by each. Publishing writes
/// it (<see cref="Publisher"/>) and recomputes a page's placed subtree when the page's own changes or it moves
/// (<see cref="CascadeAsync"/>), as it recomputes paths.
/// </summary>
internal static class Visibilities
{
    /// <summary>The effective visibility of an entry of <paramref name="type"/> with its own visibility, under a parent's (a placed tree page's), if any.</summary>
    public static VisibilityRule Effective(ContentTypeSchema? type, string own, string? parentEffective) =>
        VisibilityRule.Parse(own).And(type?.MinimumVisibility ?? VisibilityRule.Public).And(VisibilityRule.Parse(parentEffective));

    /// <summary>The cache tags a visibility change purges: the entry's, its type's listings and, for a tree page, its trees, in the locales given.</summary>
    public static List<string> Tags(Guid entry, string type, string? site, bool tree, IEnumerable<string> locales)
    {
        var tags = new List<string> { $"e:{entry}" };
        if (site is not null)
        {
            foreach (var locale in locales.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                tags.Add($"l:{site}:{type}:{locale}");
                if (tree)
                {
                    tags.Add($"r:{site}:{locale}");
                }
            }
        }
        return tags;
    }

    /// <summary>The event a visibility change publishes (its own, or its effective one).</summary>
    public static void Emit(OperationContext ctx, Guid entry, string type, string? site, Guid? changesetId, string own, string effective, IReadOnlyList<string> tags) =>
        ctx.Emit(EventTypes.EntryVisibilityChanged, entry, changesetId,
            new EntryVisibilityChangedPayload(type, site, VisibilityRule.Parse(own).ToNames(), VisibilityRule.Parse(effective).Requirements),
            AroniaJson.Context.EntryVisibilityChangedPayload, tags);

    /// <summary>
    /// Recomputes the effective visibility of the placed descendants of <paramref name="roots"/> (pages whose effective
    /// visibility the publish changed), given what is known now (<paramref name="known"/>: the publish's own entries,
    /// which it wrote and which are skipped), writes the ones that change, and announces each. Returns them. The
    /// descendants were locked before the publish's first write (<see cref="Publisher.LockSubtreesAsync"/>).
    /// </summary>
    public static async ValueTask<IReadOnlyList<Guid>> CascadeAsync(OperationContext ctx, IReadOnlyCollection<Guid> roots, IDictionary<Guid, string> known,
        IReadOnlySet<Guid> written, string? site, Guid? changesetId, CancellationToken ct)
    {
        if (roots.Count == 0)
        {
            return [];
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
            var effective = Effective(ctx.Schema.FindType(row.Type), row.Visibility, parent).Encoded;
            known[row.EntryId] = effective;
            if (effective != row.EffectiveVisibility)
            {
                changed.Add((row.EntryId, effective));
                events.Add(row);
            }
        }
        await ctx.Content.SetEffectiveVisibilityAsync(changed, ct).ConfigureAwait(false);
        var locales = site is not null ? ctx.Schema.FindSite(site)?.Locales ?? [] : [];
        foreach (var row in events)
        {
            Emit(ctx, row.EntryId, row.Type, site, changesetId, row.Visibility, known[row.EntryId], Tags(row.EntryId, row.Type, site, tree: true, locales));
        }
        return [.. changed.Select(c => c.Entry)];
    }
}
