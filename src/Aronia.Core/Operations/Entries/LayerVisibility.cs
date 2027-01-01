using Aronia.Content;

namespace Aronia.Operations.Entries;

/// <summary>
/// Who could read an entry if the layer it was loaded in were published as it is (docs/spec/09-security.md#visibility-m20): its own
/// visibility, its type's minimum and those of every page above it, all as the layer has them. <see cref="Visibilities"/> has the rule.
/// </summary>
internal static class LayerVisibility
{
    /// <param name="includeLastLive">
    /// Whether the stored effective visibility (what readers had when the page was last published, public for one that never
    /// was) is counted too: for decisions that copy or embed content out of it, not for judging whether a move widens it.
    /// </param>
    public static async ValueTask<VisibilityRule> EffectiveAsync(OperationContext ctx, LoadedEntry loaded, CancellationToken ct, bool includeLastLive = false, ChainReads? reads = null)
    {
        var rule = Visibilities.Effective(loaded.Type, loaded.Visibility, null);
        if (includeLastLive)
        {
            // Public for a page that never was live, and the stored published rule for one that was.
            rule = rule.And(VisibilityRule.Parse(loaded.Entry.EffectiveVisibility));
        }
        if (!loaded.Type.IsTreePage || loaded.CurrentParent is not { } parent)
        {
            return rule;
        }
        reads ??= new ChainReads(ctx);
        await reads.PrefetchAsync([(parent, loaded.Layer)], ct).ConfigureAwait(false);
        var met = new HashSet<Guid> { loaded.Entry.Id };
        for (Guid? next = parent; next is { } id && met.Add(id);)
        {
            if (await reads.FindAsync(id, loaded.Layer, ct).ConfigureAwait(false) is not { } above)
            {
                return rule.And(VisibilityRule.Parse((await ctx.Content.GetEffectiveVisibilitiesAsync([id], ct).ConfigureAwait(false)).GetValueOrDefault(id)));
            }
            rule = Visibilities.Effective(above.Type, above.Visibility, rule.Encoded);
            if (above.Placement is null)
            {
                // Taken down: the one it was last live with counts too, as in its drafts' documents (public for a page that never was live).
                rule = rule.And(VisibilityRule.Parse(above.Entry.EffectiveVisibility));
            }
            next = above.Type.IsTreePage ? above.CurrentParent : null;
        }
        return rule;
    }
}
