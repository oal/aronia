using Aronia.Operations.Access;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Changesets;

/// <summary>
/// Who sees a changeset and who may rename it (docs/spec/09-security.md#changesets-and-sites). An actor who reads only
/// some sites sees a changeset that has no entries, one with an entry of a site they read (a shared entry is one everybody
/// reads), and one they own or wrote to. Any other is, for them, not there. Everything that hands a changeset to an actor
/// asks here: <see cref="ChangesetRules.GetAsync"/> and <see cref="ChangesetRules.LockAsync"/> for one, a store's list by
/// the same condition. An actor who reads every site is never asked about, and nothing is read for them.
/// </summary>
internal static class ChangesetAccess
{
    /// <summary>What a store filters by for this actor; null when they see every changeset.</summary>
    public static ChangesetAudience? AudienceOf(Actor actor) =>
        actor.ReadableSites is { } sites ? new ChangesetAudience([.. sites, ChangesetAudience.Shared], actor.Kind, actor.Id) : null;

    /// <summary>The answer for an id that names no changeset, and for one the actor doesn't see.</summary>
    public static ProblemException Unknown(Guid id) =>
        Fail.NotFound(NotFoundReason.Changeset, $"There is no changeset '{id}'.", "List changesets with changesets.list.");

    /// <summary>Whether the actor sees an existing changeset. One seen stays so for the rest of the operation.</summary>
    public static async ValueTask<bool> SeesAsync(OperationContext ctx, Guid id, CancellationToken ct)
    {
        if (AudienceOf(ctx.Actor) is not { } audience || ctx.SeenChangesets.Contains(id))
        {
            return true;
        }
        if (!(await ctx.Content.GetSeenChangesetsAsync([id], audience, ct).ConfigureAwait(false)).Contains(id))
        {
            return false;
        }
        ctx.SeenChangesets.Add(id);
        return true;
    }

    /// <summary><see cref="SeesAsync(OperationContext, Guid, CancellationToken)"/> before the operation's transaction is open.</summary>
    public static async ValueTask<bool> SeesAsync(IContentStore content, Actor actor, Guid id, CancellationToken ct)
    {
        if (AudienceOf(actor) is not { } audience)
        {
            return true;
        }
        return (await content.GetSeenChangesetsAsync([id], audience, ct).ConfigureAwait(false)).Contains(id);
    }

    /// <summary>Refuses an existing changeset the actor doesn't see, as one that doesn't exist.</summary>
    public static async ValueTask RequireSeenAsync(OperationContext ctx, Guid id, CancellationToken ct)
    {
        if (!await SeesAsync(ctx, id, ct).ConfigureAwait(false))
        {
            throw Unknown(id);
        }
    }

    /// <summary>Those of these changesets the actor doesn't see, in one read.</summary>
    public static async ValueTask<IReadOnlySet<Guid>> UnseenAsync(OperationContext ctx, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0 || AudienceOf(ctx.Actor) is not { } audience)
        {
            return new HashSet<Guid>();
        }
        var seen = await ctx.Content.GetSeenChangesetsAsync(ids, audience, ct).ConfigureAwait(false);
        return ids.Where(id => !seen.Contains(id)).ToHashSet();
    }

    /// <summary>
    /// Whether the actor may change what a changeset they see is called (<c>changesets.update</c>): its owner may, and so
    /// may anyone who may change content in one of its sites. A changeset of shared entries alone takes a grant without a
    /// site limit, as those entries do. One without entries takes no more than the operation itself.
    /// </summary>
    public static async ValueTask<bool> MayRenameAsync(OperationContext ctx, ChangesetRow changeset, CancellationToken ct)
    {
        var actor = ctx.Actor;
        // Asking the executor's policy for the operation itself covers its scope and permission, and anything a host
        // policy adds: a person who can't call changesets.update isn't shown as able to rename.
        if (await ctx.Policy.AuthorizeAsync(actor, OperationContext.DescriptorOf(typeof(UpdateChangeset)), IOperationPolicy.NoInput, ct).ConfigureAwait(false) is not null)
        {
            return false;
        }
        if (actor.Grants is not { } grants || (changeset.Owner.Kind == actor.Kind && changeset.Owner.Id == actor.Id))
        {
            return true;
        }
        var sites = await ctx.Content.GetChangesetSitesAsync([changeset.Id], ct).ConfigureAwait(false);
        if (sites.Count > 0)
        {
            return sites.Any(s => actor.MayIn(Permissions.ContentWrite, s.Site));
        }
        var (_, entries) = await ctx.Content.ListChangesetEntriesAsync(changeset.Id, null, 1, ct).ConfigureAwait(false);
        return entries == 0 || grants.Any(g => g.Limits.Site is null && g.Allows(Permissions.ContentWrite));
    }

    /// <summary>
    /// Whether the reader reads every site these entries' changesets touch (shared entries need no site). The same rule decides
    /// whether an approval counts and whether <c>changesets.approve</c> is refused before the approval is recorded.
    /// </summary>
    public static bool ReadsAllSites(Actor reader, IEnumerable<string> sites) =>
        reader.ReadableSites is null || sites.All(reader.ReadsSite);

    /// <summary><see cref="ReadsAllSites"/> from the sites of a changeset's entries; no read for an actor without limited grants.</summary>
    public static async ValueTask<bool> ReadsAllSitesAsync(OperationContext ctx, Guid changesetId, Actor reader, CancellationToken ct)
    {
        if (reader.ReadableSites is null)
        {
            return true;
        }
        var sites = await ctx.Content.GetChangesetSitesAsync([changesetId], ct).ConfigureAwait(false);
        return ReadsAllSites(reader, sites.Select(s => s.Site));
    }

    /// <summary>Refuses a rename <see cref="MayRenameAsync"/> doesn't allow.</summary>
    public static async ValueTask RequireRenameAsync(OperationContext ctx, ChangesetRow changeset, CancellationToken ct)
    {
        if (!await MayRenameAsync(ctx, changeset, ct).ConfigureAwait(false))
        {
            var who = ctx.Actor.Name ?? ctx.Actor.Id;
            throw Fail.Refused(RefusedReason.MissingPermission,
                $"'{ctx.Operation.Name}' needs the changeset's owner, or a grant that may change its entries; {who} is neither.",
                "Its owner, or someone whose grants cover its entries where they are, can rename it. Don't try to reach the same result through another operation.",
                [new ProblemError("/changeset", "missingPermission", "needs the changeset's owner, or a grant that may change its entries")]);
        }
    }
}
