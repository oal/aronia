using Aronia.Events;
using Aronia.Json;
using Aronia.Operations.Changesets;
using Aronia.Operations.Comments;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// The final stage shared by every publish: locks the subtrees the validated outcomes need, closes the changeset when
/// there is one, writes the entries, and records the changeset's closing event. Callers have already prepared and
/// validated the outcomes, hold the publish lock and whichever changeset and entry locks their transaction needs, and
/// own any flush, event append and commit after this returns.
/// </summary>
internal static class PublishFinalization
{
    /// <summary>A changeset whose content hash matched and whose approvals cover that hash, from <see cref="CheckApprovalAsync"/>.</summary>
    internal sealed record ApprovedChangeset(ChangesetRow Changeset, string ContentHash);

    /// <summary>What a changeset publish wrote and the row it closed.</summary>
    internal sealed record ChangesetResult(ChangesetRow Published, List<EntryPublication> Publications);

    private sealed record Finalization(List<EntryPublication> Publications, ChangesetRow? Published);

    /// <summary>
    /// Checks <paramref name="expectedHash"/> against the changeset's content and that its approvals cover that hash.
    /// A publish takes <see cref="ApprovedChangeset"/> from here, so a publish passes the checked hash.
    /// </summary>
    public static async ValueTask<ApprovedChangeset> CheckApprovalAsync(OperationContext ctx, ChangesetRow changeset, string? expectedHash, CancellationToken ct)
    {
        var hash = await ChangesetRules.CheckContentHashAsync(ctx, changeset, expectedHash, ct).ConfigureAwait(false);
        await ChangesetReviews.EnsureApprovedAsync(ctx, changeset, hash, ct).ConfigureAwait(false);
        return new ApprovedChangeset(changeset, hash);
    }

    /// <summary>Locks the subtrees and writes a change made now, with no changeset.</summary>
    public static async ValueTask<List<EntryPublication>> FinalizeDirectAsync(OperationContext ctx, IReadOnlyList<EntryOutcome> outcomes, CancellationToken ct,
        IReadOnlyDictionary<Guid, PublishParty>? parties = null, IReadOnlyList<RouteRow>? earlier = null)
    {
        var finalized = await FinalizeAsync(ctx, outcomes, ct, approved: null, parties, earlier).ConfigureAwait(false);
        return finalized.Publications;
    }

    /// <summary>
    /// Locks the subtrees, marks <paramref name="approved"/>'s changeset published and records the closed sites before
    /// writing the entries, then takes the changeset's draft-routes lock, clears its content and emits its published event.
    /// </summary>
    public static async ValueTask<ChangesetResult> FinalizeChangesetAsync(OperationContext ctx, IReadOnlyList<EntryOutcome> outcomes, CancellationToken ct,
        ApprovedChangeset approved, IReadOnlyDictionary<Guid, PublishParty>? parties = null)
    {
        var finalized = await FinalizeAsync(ctx, outcomes, ct, approved, parties, earlier: null).ConfigureAwait(false);
        return finalized.Published is { } published
            ? new ChangesetResult(published, finalized.Publications)
            : throw new InvalidOperationException("A changeset publish didn't close its changeset.");
    }

    private static async ValueTask<Finalization> FinalizeAsync(OperationContext ctx, IReadOnlyList<EntryOutcome> outcomes, CancellationToken ct,
        ApprovedChangeset? approved, IReadOnlyDictionary<Guid, PublishParty>? parties, IReadOnlyList<RouteRow>? earlier)
    {
        var drafted = await Publisher.LockSubtreesAsync(ctx, outcomes, ct).ConfigureAwait(false);
        if (approved is null)
        {
            var direct = await Publisher.WriteAsync(ctx, outcomes, null, drafted, ct, earlier, parties).ConfigureAwait(false);
            return new Finalization(direct, null);
        }
        var changeset = approved.Changeset;
        var hash = approved.ContentHash;

        // Recorded first, so the changeset's own changes no longer count as pending when draft documents are reprojected.
        var published = ChangesetRules.Touch(ctx, changeset) with
        {
            State = ChangesetStates.Published,
            PublishAt = null,
            PublishedAt = ctx.Now,
            ContentHash = hash,
            Failure = null,
        };
        await ctx.Content.UpdateChangesetAsync(published, ct).ConfigureAwait(false);
        // Who sees it afterwards goes by the sites it had: read before the drafts that name them go.
        await ctx.Content.RecordClosedSitesAsync(changeset.Id, ct).ConfigureAwait(false);
        var publications = await Publisher.WriteAsync(ctx, outcomes, changeset.Id, drafted, ct, parties: parties).ConfigureAwait(false);
        // Its derived routes go with the layer, under the lock whoever derives them holds (ADR 0022, #195).
        await ctx.Content.LockDraftRoutesAsync(changeset.Id, ct).ConfigureAwait(false);
        await ctx.Content.DeleteChangesetContentAsync(changeset.Id, ct).ConfigureAwait(false);

        List<EntryPublication> eventEntries = publications;
        List<EntryPublication> tagged = publications;
        if (parties is not null)
        {
            eventEntries = [.. publications.Where(p => parties[p.EntryId] is { ChangesetId: { } cs, Takedown: false } && cs == changeset.Id)];
            tagged = [.. publications.Where(p => !parties[p.EntryId].Takedown)];
        }
        var entries = eventEntries
            .OrderBy(p => p.EntryId)
            .Select(p => new ChangesetPublishedEntry(p.EntryId, p.After.Entry.Type, p.Published, p.Unpublished, p.After.Entry.Lifecycle,
                [.. Publishing.LiveKeys(ctx.Schema, p.After).Select(k => k.Locale)]))
            .ToList();
        var tags = tagged.SelectMany(p => p.CacheTags).Distinct().ToList();
        ctx.Emit(EventTypes.ChangesetPublished, null, changeset.Id, new ChangesetPublishedPayload(changeset.Title, hash, entries) { Kind = changeset.Kind, Owner = changeset.Owner },
            AroniaJson.Context.ChangesetPublishedPayload, tags);
        await CommentRules.PublishedAsync(ctx, changeset.Id, ct).ConfigureAwait(false);
        return new Finalization(publications, published);
    }
}
