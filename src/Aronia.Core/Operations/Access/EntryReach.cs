using Aronia.Content;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Access;

/// <summary>An entry in a locale; null for what its locales share.</summary>
public readonly record struct EntryVariant(Guid Entry, string? Locale);

/// <summary>
/// Which entries a permission reaches (docs/spec/09-security.md#grant-limits-m21), for a module's operation that reads
/// something about many entries. It holds no rule of its own: where each entry is, in the shared drafts, is worked out as the core's
/// own checks do, and the executor's policy decides (<see cref="IOperationPolicy.AuthorizeEntries"/>).
/// </summary>
public static class EntryReach
{
    /// <summary>
    /// Whether the actor has the permission for a whole site: by a grant without limits, or by one limited to that site alone.
    /// What a site's totals need.
    /// </summary>
    public static bool WholeSite(OperationContext ctx, string permission, string site)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        return ctx.Actor.HasPermissionEverywhere(permission)
            || (ctx.Actor.Grants ?? []).Any(g => g.Allows(permission) && g.Limits.SiteOnly && g.Limits.Site == site);
    }

    /// <summary>
    /// The variants among <paramref name="variants"/> where the actor has the permission. Read in bulk: the number of
    /// queries follows how deep addresses hang under other entries, never how many variants are asked about.
    /// </summary>
    public static async ValueTask<IReadOnlySet<EntryVariant>> WhereAsync(OperationContext ctx, string permission, IReadOnlyCollection<EntryVariant> variants,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(variants);
        IReadOnlyList<string> permissions = [permission];
        if (EntryLimits.Unlimited(ctx, permissions))
        {
            return variants.ToHashSet();
        }
        var result = new HashSet<EntryVariant>();
        if (variants.Count == 0 || !ctx.Actor.HasPermission(permission))
        {
            return result;
        }
        var places = await EntryLimits.PlacesAsync(ctx, variants.Select(v => v.Entry).ToHashSet(), cancellationToken).ConfigureAwait(false);
        foreach (var variant in variants)
        {
            if (!places.TryGetValue(variant.Entry, out var at))
            {
                continue;
            }
            var place = at.Place with { Locales = [at.HasVariants ? variant.Locale : null] };
            if (ctx.Policy.AuthorizeEntries(ctx.Actor, ctx.Operation, permissions, [place]) is null)
            {
                result.Add(variant);
            }
        }
        return result;
    }
}
