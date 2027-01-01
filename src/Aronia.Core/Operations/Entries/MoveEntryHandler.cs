using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Events;
using Aronia.Json;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// Moves a tree page (docs/spec/03-content-model.md#entries): a published page moves now through the publishing pipeline
/// (validated against the future state: tree rules, cycles, its subtree's routes), confirmed with the token from its dry
/// run, which lists the routes it changes; or it is recorded as a <c>move</c> change in a changeset; a page that isn't
/// published yet gets a new drafted parent and draft sort key. Siblings are ordered by fractional sort keys, placed and
/// unplaced pages alike, so a reorder changes the moved page's key only.
/// </summary>
internal sealed class MoveEntryHandler : IOperationHandler<MoveEntry, EntryWriteResult>
{
    /// <summary>How many route changes a move's result lists (it says how many there are).</summary>
    public const int MaxListedRoutes = 100;

    public async ValueTask<EntryWriteResult> Handle(MoveEntry op, OperationContext ctx, CancellationToken ct)
    {
        if (ChangeRecording.Recorded(ctx, op.Changeset, op.Target))
        {
            return await RecordAsync(ctx, op, ct).ConfigureAwait(false);
        }
        await ctx.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: true, ct).ConfigureAwait(false);
        var (parent, sortKey, reKeys) = await TargetAsync(ctx, op, loaded, ct).ConfigureAwait(false);
        var locale = EntryLoader.ResolveLocale(ctx, loaded.Entry, loaded.Type, null);

        if (loaded.Placement is null)
        {
            // Not published: the drafted parent and sort key change, checked like a publish would (tree rules, cycles).
            if (parent == loaded.CurrentParent && (sortKey is null || sortKey == loaded.Created?.SortKey))
            {
                return Unpublishing.Result(ctx, await EntryLoader.BuildViewAsync(ctx, loaded, locale, ct).ConfigureAwait(false), unchanged: true,
                    [new WriteWarning("nothingToMove", null, "The page is already there.")]);
            }
            // Under a new parent without a position: after its siblings there.
            sortKey ??= FractionalIndex.Between(await ctx.Content.GetLastChildKeyAsync(loaded.Entry.SiteId!, parent, ct).ConfigureAwait(false), null);
            var moved = loaded with { Placement = new PlacementRow(loaded.Entry.Id, parent, sortKey, loaded.Entry.SiteId!) };
            await EntryLimits.RequireMoveAsync(ctx, loaded, parent, ct).ConfigureAwait(false);
            await CheckAsync(ctx, moved, parent != loaded.CurrentParent, ct).ConfigureAwait(false);
            await CheckDepthAsync(ctx, loaded, parent, null, ct).ConfigureAwait(false);
            await WarnWidensAsync(ctx, loaded, moved, ct).ConfigureAwait(false);
            await ApplyReKeysAsync(ctx, null, reKeys, ct).ConfigureAwait(false);
            await ctx.Content.SetDraftPlaceAsync(loaded.Entry.Id, parent, sortKey, ct).ConfigureAwait(false);
            ctx.RecordSharedStateChange(loaded.Entry.Id);
            // Under another parent the page's path changes in the shared draft and in every changeset that drafts it: the
            // projection takes those layers' draft-routes locks exclusively, all at once, before it reads them.
            var movedParent = parent != loaded.CurrentParent;
            var after = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct).ConfigureAwait(false);
            await DraftProjection.RefreshAsync(ctx, [after.Entry.Id], ct, lockDraftRoutes: !movedParent, moving: movedParent).ConfigureAwait(false);
            ctx.Emit(EventTypes.EntryMoved, after.Entry.Id, new EntryMovedPayload(after.Entry.Type, after.Entry.SiteId, parent, [], []), AroniaJson.Context.EntryMovedPayload);
            return Unpublishing.Result(ctx, await EntryLoader.BuildViewAsync(ctx, after, locale, ct).ConfigureAwait(false), unchanged: false);
        }

        if (loaded.Placement.ParentId == parent && (sortKey is null || sortKey == loaded.Placement.SortKey))
        {
            return Unpublishing.Result(ctx, await EntryLoader.BuildViewAsync(ctx, loaded, locale, ct).ConfigureAwait(false), unchanged: true,
                [new WriteWarning("nothingToMove", null, "The page is already there.")]);
        }
        await CheckDepthAsync(ctx, loaded, parent, null, ct).ConfigureAwait(false);
        // The page and its subtree's canonical routes before and after: what the dry run shows and the call confirms.
        var subtree = new List<Guid> { loaded.Entry.Id };
        subtree.AddRange(await ctx.Content.GetSubtreeAsync(loaded.Entry.Id, ct).ConfigureAwait(false));
        var before = await ctx.Content.GetCanonicalRoutesAsync(subtree, ct).ConfigureAwait(false);
        // What the confirm token binds to (publishing seals what the operation observed, so before it): the pages that move
        // with it and their routes, the target parent's routes and where the page goes. A child published under the page
        // since the dry run, or the target parent renamed and published, changes the URLs the dry run listed.
        var parentRoutes = parent is { } target ? await ctx.Content.GetCanonicalRoutesAsync([target], ct).ConfigureAwait(false) : [];
        ctx.Observe($"move:{loaded.Entry.Id}", string.Join(";", subtree.Order()) + "|" +
            string.Join(";", before.Concat(parentRoutes).Select(r => $"{r.EntryId}:{r.SiteId}:{r.Locale}:{r.Path}").Order(StringComparer.Ordinal)) + "|" +
            $"{parent}:{sortKey}");
        // Under another parent the subtree's effective visibility follows the new one (M20): the pages it changes, which the
        // confirm token binds to too. Publishing refuses a widening to an actor without content.visibility.
        var visibility = parent != loaded.Placement.ParentId
            ? await Visibilities.AffectedAsync(ctx, loaded, loaded.Visibility, loaded.Placement.ParentId, VisibilityRule.Parse(loaded.Visibility), parent, ct).ConfigureAwait(false)
            : null;
        var plan = new EntryPlan(loaded) { Move = new PlacementRow(loaded.Entry.Id, parent, sortKey ?? "", loaded.Entry.SiteId!) };
        await Publisher.RunAsync(ctx, [plan], ct).ConfigureAwait(false);
        // Unplaced siblings re-keyed around the new key: written after publishing took its locks (draft keys only).
        await ApplyReKeysAsync(ctx, null, reKeys, ct).ConfigureAwait(false);
        var routes = RouteMoves(before, await ctx.Content.GetCanonicalRoutesAsync(subtree, ct).ConfigureAwait(false));
        var published = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct).ConfigureAwait(false);
        if (ctx.Operation.Name == "entries.move")
        {
            // A move of a published page changes the live site's order, and its subtree's URLs when the parent changes:
            // the person sees what it does first (a plan's move step was confirmed with the plan).
            ctx.RequireConfirmation(NeedsConfirmationReason.ConfirmTokenRequired, "The move needs confirming",
                routes.Count == 0
                    ? "Moving a published page changes the order of pages on the live site now."
                    : $"Moving a published page changes the live site now: {routes.Count} {(routes.Count == 1 ? "URL changes" : "URLs change")}, and each old one redirects to the new one.",
                OperationContext.ConfirmHint(ctx.Operation, ctx.Actor,
                    "Run entries.move with dryRun=true, review its 'moved' routes (and 'visibility', the pages it makes more public), then repeat the call with its confirmToken (Aronia-Confirm-Token). " +
                    "Moves in a changeset need no confirming unless they make pages more public."));
        }
        else if (visibility is { Widens: true })
        {
            ConfirmWidening(ctx, visibility, live: true);
        }
        return Unpublishing.Result(ctx, await EntryLoader.BuildViewAsync(ctx, published, locale, ct).ConfigureAwait(false), unchanged: false) with
        {
            Moved = new MoveInfo([.. routes.Take(MaxListedRoutes)], routes.Count),
            Visibility = visibility is { Count: > 0 } ? visibility : null,
        };
    }

    /// <summary>
    /// A move that makes pages more public (out of a members-only section into a public one) needs the dry run's confirm
    /// token, as <c>entries.setVisibility</c>'s widening does (docs/spec/09-security.md#visibility-m20).
    /// </summary>
    private static void ConfirmWidening(OperationContext ctx, VisibilityInfo visibility, bool live)
    {
        var pages = visibility.Count == 1 ? "1 page" : $"{visibility.Count} pages";
        ctx.RequireConfirmation(NeedsConfirmationReason.ConfirmTokenRequired, "Making content more public needs confirming",
            live ? $"The move lets more readers read {pages} on the live site now." : $"The move lets more readers read {pages} once the changeset publishes.",
            OperationContext.ConfirmHint(ctx.Operation, ctx.Actor,
                $"Run {ctx.Operation.Name} with dryRun=true, review its 'visibility.pages', then repeat the call with its confirmToken (Aronia-Confirm-Token)."));
    }

    /// <summary>
    /// Warns when a page that was taken down goes where more readers could read it than when it was last live: nobody reads it yet, and
    /// publishing it there needs <c>content.visibility</c> (<see cref="Publisher.CheckWideningAsync"/>).
    /// </summary>
    private static async ValueTask WarnWidensAsync(OperationContext ctx, LoadedEntry loaded, LoadedEntry moved, CancellationToken ct)
    {
        if (!loaded.WasEverLive || moved.CurrentParent == loaded.CurrentParent)
        {
            return;
        }
        var was = VisibilityRule.Parse(loaded.Entry.EffectiveVisibility);
        var after = await LayerVisibility.EffectiveAsync(ctx, moved, ct).ConfigureAwait(false);
        if (after.Widens(was))
        {
            ctx.Warn(new WriteWarning("publishingWidens", null,
                $"When the page was last published, {was.Describe()} could read it. Published here, it can be read by {after.Describe()}, and publishing it needs the permission '{Access.Permissions.ContentVisibility}'."));
        }
    }

    /// <summary>The canonical routes whose path changed, in entry, site and locale order.</summary>
    private static List<RouteMove> RouteMoves(IReadOnlyList<RouteRow> before, IReadOnlyList<RouteRow> after)
    {
        var now = after.ToDictionary(r => (r.EntryId, r.SiteId, r.Locale), r => r.Path);
        return [.. before
            .Where(r => now.TryGetValue((r.EntryId, r.SiteId, r.Locale), out var path) && path != r.Path)
            .OrderBy(r => r.EntryId).ThenBy(r => r.SiteId, StringComparer.Ordinal).ThenBy(r => r.Locale, StringComparer.Ordinal)
            .Select(r => new RouteMove(r.EntryId, r.SiteId, r.Locale, r.Path, now[(r.EntryId, r.SiteId, r.Locale)]))];
    }

    /// <summary>Records the move in a changeset (replacing an earlier move of the page there), to happen when it publishes.</summary>
    private static async ValueTask<EntryWriteResult> RecordAsync(OperationContext ctx, MoveEntry op, CancellationToken ct)
    {
        var resolved = await WriteTargets.ResolveAsync(ctx, op.Changeset, op.Target, ct, entry: op.Entry.Id).ConfigureAwait(false);
        var changeset = resolved.Changeset ?? throw new InvalidOperationException("A recorded move needs a changeset.");
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct, layer: changeset.Id).ConfigureAwait(false);
        var (parent, sortKey, reKeys) = await TargetAsync(ctx, op, loaded, ct, changeset.Id).ConfigureAwait(false);
        var current = loaded.Placement?.SortKey ?? loaded.Created?.SortKey;
        if (parent == loaded.CurrentParent && (sortKey is null || sortKey == current))
        {
            var unchangedLocale = EntryLoader.ResolveLocale(ctx, loaded.Entry, loaded.Type, null);
            return Unpublishing.Result(ctx, await EntryLoader.BuildViewAsync(ctx, loaded, unchangedLocale, ct).ConfigureAwait(false), unchanged: true,
                [new WriteWarning("nothingToMove", null, "The page is already there.")], target: WriteTarget.For(changeset));
        }
        // Under a new parent without a position: after its siblings there as the changeset leaves them, so the page has a
        // place the changeset's tree shows and other moves can name.
        sortKey ??= FractionalIndex.Between(await LastKeyAsync(ctx, changeset.Id, loaded.Entry.SiteId!, parent, loaded.Entry.Id, ct).ConfigureAwait(false), null);
        var moved = loaded with { Placement = new PlacementRow(loaded.Entry.Id, parent, sortKey, loaded.Entry.SiteId!), Moved = true };
        await EntryLimits.RequireMoveAsync(ctx, loaded, parent, ct).ConfigureAwait(false);
        if (parent != loaded.CurrentParent)
        {
            // Under another parent: the cycle check reads the changeset's own moves, so two moves into it at once (a under b, b
            // under a) take turns on its draft-routes lock, which the move's projection takes anyway, and the second sees the first.
            await ctx.Content.LockDraftRoutesAsync(changeset.Id, ct).ConfigureAwait(false);
        }
        await CheckAsync(ctx, moved, parent != loaded.CurrentParent, ct, changeset.Id).ConfigureAwait(false);
        await CheckDepthAsync(ctx, loaded, parent, changeset.Id, ct).ConfigureAwait(false);
        // A published page under another parent: the pages whose effective visibility it changes when the changeset
        // publishes (from what readers have now). Making them more public needs content.visibility and confirming.
        VisibilityInfo? visibility = null;
        var published = await ctx.Content.GetPlacementAsync(loaded.Entry.Id, ct).ConfigureAwait(false);
        if (published is null)
        {
            await WarnWidensAsync(ctx, loaded, moved, ct).ConfigureAwait(false);
        }
        if (published is { } placed && placed.ParentId != parent)
        {
            visibility = await Visibilities.AffectedAsync(ctx, loaded, loaded.Entry.Visibility, placed.ParentId, VisibilityRule.Parse(loaded.Visibility), parent, ct)
                .ConfigureAwait(false);
            if (visibility.Widens)
            {
                Visibilities.RequirePermissionToWiden(ctx, "The move", visibility.Count);
                // Grant limits: content.visibility under the new parent, where the page widens (ADR 0033).
                await EntryLimits.RequireUnderAsync(ctx, loaded.Entry.Id, loaded.Entry.SiteId, loaded.Type.Key, loaded.Entry.CreatedBy.Id, parent, changeset.Id,
                    EntryLimits.All(loaded), ct, [Access.Permissions.ContentVisibility]).ConfigureAwait(false);
                ConfirmWidening(ctx, visibility, live: false);
            }
        }

        await ApplyReKeysAsync(ctx, changeset.Id, reKeys, ct).ConfigureAwait(false);
        await ctx.Content.DeleteChangesAsync(changeset.Id, loaded.Entry.Id, ChangeKinds.Move, ct).ConfigureAwait(false);
        var payload = new JsonObject { ["parent"] = parent?.ToString(), ["sortKey"] = sortKey };
        await ctx.Content.InsertChangeAsync(new ChangeRow(changeset.Id, loaded.Entry.Id, null, ChangeKinds.Move, payload, ctx.Now, ctx.Actor.ToRef()), ct).ConfigureAwait(false);
        ctx.Emit(EventTypes.ChangesetChangeAdded, loaded.Entry.Id, changeset.Id, new ChangesetChangePayload(loaded.Entry.Id, ChangeKinds.Move, null),
            AroniaJson.Context.ChangesetChangePayload);

        var after = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct, layer: changeset.Id).ConfigureAwait(false);
        await DraftProjection.ProjectLayerAsync(ctx, after, await ctx.Content.GetEntryChangesAsync(after.Entry.Id, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        var locale = EntryLoader.ResolveLocale(ctx, after.Entry, after.Type, null);
        return Unpublishing.Result(ctx, await EntryLoader.BuildViewAsync(ctx, after, locale, ct).ConfigureAwait(false), unchanged: false,
            target: WriteTarget.For(changeset)) with { Visibility = visibility is { Count: > 0 } ? visibility : null };
    }

    /// <summary>The new parent (the current one for a reorder) and a sort key between the named siblings, if any were named.</summary>
    /// <param name="layer">
    /// The changeset a recorded move goes into: its earlier recorded moves place siblings where it will, so reordering
    /// several pages in one changeset orders them as the moves say, not as they were published.
    /// </param>
    private static async ValueTask<(Guid? Parent, string? SortKey, IReadOnlyList<ReKey> ReKeys)> TargetAsync(OperationContext ctx, MoveEntry op, LoadedEntry loaded,
        CancellationToken ct, Guid? layer = null)
    {
        if (!loaded.Type.IsTreePage || loaded.Entry.SiteId is not { } siteId)
        {
            throw Fail.Usage(UsageReason.BadInput, $"'{loaded.Type.Key}' entries aren't placed in a site's tree, so they can't be moved.",
                "Only tree pages (route pattern .Parent().Slug()) move; other pages follow their route pattern.");
        }
        var parent = op.Root == true ? null : op.Parent is { } p ? p.Id : loaded.CurrentParent;
        await LockPlacementAsync(ctx, siteId, layer, parent, ct).ConfigureAwait(false);
        if (op.After is null && op.Before is null)
        {
            return (parent, null, []);
        }
        var (low, high, reKeys) = await NeighboursAsync(ctx, layer, siteId, parent, loaded.Entry.Id, op.After, op.Before, ct).ConfigureAwait(false);
        // Already there (under this parent, between those neighbours): the key stays, so the move changes nothing.
        var own = loaded.Placement ?? (loaded.Created is { SortKey: { Length: > 0 } createdKey } created ? new PlacementRow(loaded.Entry.Id, created.Parent, createdKey, siteId) : null);
        if (own is not null && own.ParentId == parent && own.SortKey.Length > 0 &&
            (low is null || string.CompareOrdinal(own.SortKey, low) > 0) && (high is null || string.CompareOrdinal(own.SortKey, high) < 0))
        {
            return (parent, own.SortKey, []);
        }
        return (parent, FractionalIndex.Between(low, high), reKeys);
    }

    /// <summary>
    /// Takes the placement lock under <paramref name="parent"/> in the layer (<see cref="IContentStore.LockPlacementAsync"/>):
    /// before reading the siblings' keys to choose one, so two writers never choose the same key. A plan's steps take it
    /// as they go, and a changeset the operation created itself (an agent's first write) needs none: nobody else sees it.
    /// </summary>
    internal static ValueTask LockPlacementAsync(OperationContext ctx, string siteId, Guid? layer, Guid? parent, CancellationToken ct) =>
        layer is { } created && ctx.CreatedChangesets.Contains(created) ? ValueTask.CompletedTask
            : ctx.Content.LockPlacementAsync(siteId, layer, parent, beforeWrites: !ctx.PlacesInSteps, ct);

    /// <summary>A sibling's new sort key: an unplaced page's draft key in the shared draft, or the key a changeset's change records.</summary>
    internal readonly record struct ReKey(Guid Entry, Guid? Parent, string Key, ChangeRow? Change);

    /// <summary>
    /// The sort keys a page placed right after <paramref name="after"/> and/or right before <paramref name="before"/> goes
    /// between (<see cref="Neighbours"/>), among the siblings as the layer has them. Siblings sharing a named neighbour's
    /// key (two creates before placement locks, a changeset's key meeting a shared draft's) get keys of their own first,
    /// in the tree's order, where the layer may write them: unplaced pages in the shared draft, the changeset's own
    /// creates and moves in a changeset (locked here, before the first write; the caller writes them with
    /// <see cref="ApplyReKeysAsync"/>). A placed page keeps its key, and so does an unplaced one seen from a changeset;
    /// where two of those share a key, or in a plan's steps, the answer stays <c>noRoomBetween</c>.
    /// </summary>
    internal static async ValueTask<(string? Low, string? High, IReadOnlyList<ReKey> ReKeys)> NeighboursAsync(OperationContext ctx, Guid? changeset, string siteId,
        Guid? parent, Guid excluding, EntryRef? after, EntryRef? before, CancellationToken ct)
    {
        var view = await SiblingViewAsync(ctx, changeset, siteId, parent, excluding, ct).ConfigureAwait(false);
        var rows = view.Rows;
        var reKeys = new List<ReKey>();
        if (!ctx.PlacesInSteps)
        {
            var at = rows.FirstOrDefault(r => r.EntryId == (after ?? before)!.Value.Id);
            var other = after is not null && before is { } b ? rows.FirstOrDefault(r => r.EntryId == b.Id) : null;
            foreach (var key in new[] { at?.SortKey, other?.SortKey }.Distinct())
            {
                if (key is not null && rows.Count(r => r.SortKey == key) > 1 && ReKeyBlock(rows, key, changeset, view) is { } moved)
                {
                    reKeys.AddRange(moved);
                    var keys = moved.ToDictionary(m => m.Entry, m => m.Key);
                    rows = [.. rows.Select(r => keys.TryGetValue(r.EntryId, out var k) ? r with { SortKey = k } : r).OrderBy(r => r.SortKey, StringComparer.Ordinal)];
                }
            }
            if (reKeys.Count > 0)
            {
                await ctx.Content.LockEntriesAsync([.. reKeys.Select(r => r.Entry).Distinct().Order()], ct).ConfigureAwait(false);
            }
        }
        var (low, high) = Neighbours(rows, after, before);
        return (low, high, reKeys);
    }

    /// <summary>
    /// New keys for the siblings sharing <paramref name="key"/>, keeping their order: the one that can't be re-keyed (or
    /// the first) keeps it, those before it go between the key below and it, those after between it and the key above.
    /// Null when more than one of them can't be re-keyed.
    /// </summary>
    private static List<ReKey>? ReKeyBlock(List<PlacementRow> rows, string key, Guid? changeset, SiblingView view)
    {
        var block = rows.Where(r => r.SortKey == key).ToList();
        bool Fixed(PlacementRow r) => !view.Recorded.ContainsKey(r.EntryId) && (view.Placed.Contains(r.EntryId) || changeset is not null);
        var anchors = block.Select((r, i) => (r, i)).Where(x => Fixed(x.r)).Select(x => x.i).ToList();
        if (anchors.Count > 1)
        {
            return null;
        }
        var anchor = anchors.Count == 1 ? anchors[0] : 0;
        var below = rows.LastOrDefault(r => string.CompareOrdinal(r.SortKey, key) < 0)?.SortKey;
        var above = rows.FirstOrDefault(r => string.CompareOrdinal(r.SortKey, key) > 0)?.SortKey;
        var result = new List<ReKey>();
        var low = below;
        for (var i = 0; i < anchor; i++)
        {
            low = FractionalIndex.Between(low, key);
            result.Add(new ReKey(block[i].EntryId, block[i].ParentId, low, view.Recorded.GetValueOrDefault(block[i].EntryId)));
        }
        low = key;
        for (var i = anchor + 1; i < block.Count; i++)
        {
            low = FractionalIndex.Between(low, above);
            result.Add(new ReKey(block[i].EntryId, block[i].ParentId, low, view.Recorded.GetValueOrDefault(block[i].EntryId)));
        }
        return result;
    }

    /// <summary>Writes <see cref="NeighboursAsync"/>' new keys: an unplaced page's draft key, or a changeset change's recorded key.</summary>
    internal static async ValueTask ApplyReKeysAsync(OperationContext ctx, Guid? changeset, IReadOnlyList<ReKey> reKeys, CancellationToken ct)
    {
        var shared = new List<Guid>();
        foreach (var reKey in reKeys)
        {
            if (reKey.Change is { } change)
            {
                var payload = (JsonObject)change.Payload.DeepClone();
                payload["sortKey"] = reKey.Key;
                await ctx.Content.DeleteChangesAsync(change.ChangesetId, change.EntryId, change.Kind, ct).ConfigureAwait(false);
                await ctx.Content.InsertChangeAsync(change with { Payload = payload }, ct).ConfigureAwait(false);
            }
            else if (changeset is null)
            {
                await ctx.Content.SetDraftPlaceAsync(reKey.Entry, reKey.Parent, reKey.Key, ct).ConfigureAwait(false);
                shared.Add(reKey.Entry);
            }
        }
        if (shared.Count > 0)
        {
            ctx.RecordSharedStateChange(shared);
        }
    }

    /// <summary>
    /// The sort keys a page placed right after <paramref name="after"/> and/or right before <paramref name="before"/> goes
    /// between, among <paramref name="siblings"/> (which must hold both).
    /// </summary>
    internal static (string? Low, string? High) Neighbours(List<PlacementRow> siblings, EntryRef? after, EntryRef? before)
    {
        PlacementRow Sibling(EntryRef reference, string name) =>
            siblings.FirstOrDefault(s => s.EntryId == reference.Id)
            ?? throw Fail.Usage(UsageReason.BadInput, $"'{reference.Id}' isn't a sibling under the new parent, so the page can't go {name} it.",
                "Name a page with the same parent (in the shared draft, or as the changeset leaves its pages).", [new ProblemError("/" + name, "badInput", "Not a sibling")]);
        string? low;
        string? high;
        if (after is { } a)
        {
            low = Sibling(a, "after").SortKey;
            high = before is { } b ? Sibling(b, "before").SortKey : siblings.FirstOrDefault(s => string.CompareOrdinal(s.SortKey, low) > 0)?.SortKey;
        }
        else
        {
            high = Sibling(before!.Value, "before").SortKey;
            low = siblings.LastOrDefault(s => string.CompareOrdinal(s.SortKey, high) < 0)?.SortKey;
        }
        // Placed siblings never share a key (publishing re-keys a recorded key a sibling took, and placements_sibling_key
        // backs it), but a draft key can meet a placed one or another draft key: a named neighbour sharing its key with
        // another sibling has no gap of its own beside it, so it is refused (NeighboursAsync re-keys such siblings first
        // where it may). The other side's key may be shared: the page goes before (or after) all of those.
        foreach (var key in new[] { after is null ? null : low, before is null ? null : high })
        {
            if (key is not null && siblings.Count(s => s.SortKey == key) > 1)
            {
                throw Fail.Conflict(ConflictReason.NoRoomBetween, $"Two siblings share the sort key '{key}', so no key goes between them.",
                    "Move one of them (it gets a new key), then try again.");
            }
        }
        if (low is not null && high is not null && string.CompareOrdinal(low, high) >= 0)
        {
            throw Fail.Usage(UsageReason.BadInput, "'after' must come before 'before' among the siblings.");
        }
        return (low, high);
    }

    /// <summary>
    /// The pages under <paramref name="parent"/> in sort-key order, without <paramref name="excluding"/>: the published
    /// ones and the shared draft's pages without a placement (at their draft keys), and, for a changeset, as it will leave
    /// them (<see cref="WithChangesetAsync"/>).
    /// </summary>
    internal static async ValueTask<List<PlacementRow>> SiblingsAsync(OperationContext ctx, Guid? changeset, string siteId, Guid? parent, Guid excluding,
        CancellationToken ct) =>
        (await SiblingViewAsync(ctx, changeset, siteId, parent, excluding, ct).ConfigureAwait(false)).Rows;

    /// <summary>The most pages an <c>unplacedChildren</c> warning names.</summary>
    internal const int MaxNamedChildren = 20;

    /// <summary>
    /// Deleting a tree page hides its unplaced children (never published, or taken down: their drafted places, or a
    /// changeset's creates and moves, name it) from the tree until it is restored or they move: the warning a delete
    /// (now, or recorded in a changeset) gives, with how many and the first <see cref="MaxNamedChildren"/> in tree order;
    /// null when it has none. Its placed children are publishing's business (they refuse the delete).
    /// </summary>
    internal static async ValueTask<WriteWarning?> UnplacedChildrenWarningAsync(OperationContext ctx, Guid? changeset, LoadedEntry loaded, CancellationToken ct)
    {
        if (!loaded.Type.IsTreePage || loaded.Entry.SiteId is not { } siteId)
        {
            return null;
        }
        var view = await SiblingViewAsync(ctx, changeset, siteId, loaded.Entry.Id, loaded.Entry.Id, ct).ConfigureAwait(false);
        var unplaced = view.Rows.Where(r => !view.Placed.Contains(r.EntryId)).Select(r => r.EntryId).ToList();
        if (!ctx.InStep)
        {
            // The dry run names them, so its confirm token binds to them, in no order. A plan's result doesn't.
            ctx.Observe($"below:{loaded.Entry.Id}", string.Join(";", unplaced.Order()));
        }
        return unplaced.Count == 0
            ? null
            : new WriteWarning("unplacedChildren", null,
                $"{unplaced.Count} {(unplaced.Count == 1 ? "page under it isn't" : "pages under it aren't")} published. Deleted, it hides them from the tree " +
                "until it is restored or they are moved under another page (they stay drafts and aren't deleted).")
            {
                Count = unplaced.Count,
                Entries = [.. unplaced.Take(MaxNamedChildren)],
            };
    }

    /// <summary>
    /// <see cref="SiblingsAsync"/>' rows, with which of them are placed (and stay so in the layer) and which a changeset's
    /// change places (with that change).
    /// </summary>
    private sealed record SiblingView(List<PlacementRow> Rows, HashSet<Guid> Placed, Dictionary<Guid, ChangeRow> Recorded);

    private static async ValueTask<SiblingView> SiblingViewAsync(OperationContext ctx, Guid? changeset, string siteId, Guid? parent, Guid excluding,
        CancellationToken ct)
    {
        var placed = (await ctx.Content.GetChildPlacementsAsync(siteId, parent, ct).ConfigureAwait(false)).Where(s => s.EntryId != excluding).ToList();
        var drafted = (await ctx.Content.GetDraftChildrenAsync(siteId, parent, ct).ConfigureAwait(false)).Where(s => s.EntryId != excluding).ToList();
        return changeset is { } layer
            ? await WithChangesetAsync(ctx, layer, siteId, parent, excluding, placed, drafted, ct).ConfigureAwait(false)
            : new SiblingView(Ordered(placed, drafted), [.. placed.Select(p => p.EntryId)], []);
    }

    /// <summary>The greatest key under <paramref name="parent"/> as the changeset leaves its pages (null without any).</summary>
    internal static async ValueTask<string?> LastKeyAsync(OperationContext ctx, Guid changeset, string siteId, Guid? parent, Guid excluding, CancellationToken ct)
    {
        var last = await ctx.Content.GetLastChildKeyAsync(siteId, parent, ct).ConfigureAwait(false);
        var changed = await ctx.Content.GetLastChangedChildKeyAsync(changeset, parent, excluding, ct).ConfigureAwait(false);
        return last is null || string.CompareOrdinal(changed, last) > 0 ? changed : last;
    }

    /// <summary>
    /// Siblings in the tree's order (sites.tree's <see cref="TreeChildRow"/>): by key, placed pages (and pages a changeset
    /// places) before the unplaced pages with the same key, as publishing would move those on; the unplaced pages come
    /// in key and id order, and the sort is stable.
    /// </summary>
    private static List<PlacementRow> Ordered(IEnumerable<PlacementRow> placed, IEnumerable<PlacementRow> drafted) =>
        [.. placed.Concat(drafted).OrderBy(s => s.SortKey, StringComparer.Ordinal)];

    /// <summary>
    /// The siblings under <paramref name="parent"/> as the changeset will leave them: pages it created here are at the keys
    /// they were given, pages its recorded moves take elsewhere are gone, and pages they place here are at their recorded
    /// keys, moved on as publishing would move them where a placed sibling holds the key by now (<see cref="SiblingPlacer"/>);
    /// the shared draft's unplaced pages are at their draft keys. A page created here without a key (before draft keys) goes
    /// after its siblings when the changeset publishes, so it can't be named as a neighbour.
    /// </summary>
    private static async ValueTask<SiblingView> WithChangesetAsync(OperationContext ctx, Guid changeset, string siteId, Guid? parent, Guid excluding,
        List<PlacementRow> placed, List<PlacementRow> drafted, CancellationToken ct)
    {
        var changes = (await ctx.Content.GetChangesAsync(changeset, ct).ConfigureAwait(false)).Where(c => c.EntryId != excluding).ToList();
        if (changes.Count == 0)
        {
            return new SiblingView(Ordered(placed, drafted), [.. placed.Select(p => p.EntryId)], []);
        }
        var recorded = new Dictionary<Guid, string>();
        var recordedBy = new Dictionary<Guid, ChangeRow>();
        var gone = new HashSet<Guid>();
        foreach (var create in changes.Where(c => c.Kind == ChangeKinds.Create))
        {
            var createdParent = Guid.TryParse((string?)create.Payload["parent"], out var cp) ? cp : (Guid?)null;
            if (createdParent == parent && (string?)create.Payload["sortKey"] is { Length: > 0 } key)
            {
                recorded[create.EntryId] = key;
                recordedBy[create.EntryId] = create;
            }
        }
        foreach (var move in changes.Where(c => c.Kind == ChangeKinds.Move))
        {
            var movedParent = (string?)move.Payload["parent"] is { } text ? Guid.Parse(text) : (Guid?)null;
            var key = (string?)move.Payload["sortKey"];
            if (movedParent != parent)
            {
                recorded.Remove(move.EntryId);
                recordedBy.Remove(move.EntryId);
                gone.Add(move.EntryId);
            }
            else if (key is { Length: > 0 })
            {
                recorded[move.EntryId] = key;
                recordedBy[move.EntryId] = move;
            }
        }
        var stay = placed.Where(s => !gone.Contains(s.EntryId) && !recorded.ContainsKey(s.EntryId)).ToList();
        var placer = new SiblingPlacer(new SiblingKeyList(stay.Select(s => (siteId, s.ParentId, s.SortKey))));
        var result = stay.ToList();
        foreach (var (id, key) in recorded.OrderBy(r => PlacementRequest.AppendKey(r.Key, null), StringComparer.Ordinal))
        {
            result.Add(new PlacementRow(id, parent, placer.Place(siteId, parent, key), siteId));
        }
        return new SiblingView(Ordered(result, drafted.Where(s => !gone.Contains(s.EntryId) && !recorded.ContainsKey(s.EntryId))),
            [.. stay.Select(s => s.EntryId)], recordedBy);
    }

    /// <summary>
    /// The move's tree rules and cycle check against what is published now (publishing checks them again), as the layer has
    /// the tree: a changeset's own moves and creates first, then the shared draft's places and the published tree.
    /// </summary>
    internal static async ValueTask CheckAsync(OperationContext ctx, LoadedEntry moved, bool toAnotherParent, CancellationToken ct, Guid? changeset = null)
    {
        var plan = new EntryPlan(moved) { Move = moved.Placement };
        var outcomes = Publisher.Prepare(ctx, [plan], null);
        var layerParents = changeset is { } layer ? await LayerParentsAsync(ctx, layer, ct).ConfigureAwait(false) : null;
        await Publisher.CheckMoveAsync(ctx, new FutureState(ctx), outcomes[0].After, ct, drafted: true, layerParents, changeset, toAnotherParent).ConfigureAwait(false);
    }

    /// <summary>
    /// Refuses a move that puts the page, or one below it as the layer has the tree, more than <see cref="RoutePaths.MaxDepth"/> levels
    /// below the root and deeper than it is there, or is published: a page past the limit that the layer moved up can go back. (Publishing
    /// checks again, the pages the layer put below it meanwhile too.)
    /// </summary>
    internal static async ValueTask CheckDepthAsync(OperationContext ctx, LoadedEntry loaded, Guid? parent, Guid? changeset, CancellationToken ct)
    {
        if (ctx.DepthCheckedByPublish || parent is not { } above || above == loaded.CurrentParent)
        {
            return;
        }
        var id = loaded.Entry.Id;
        var depth = await ctx.Content.GetTreeDepthAsync(above, changeset, ct).ConfigureAwait(false) + 1;
        if (depth <= await ctx.Content.GetTreeDepthAsync(id, changeset, ct).ConfigureAwait(false) ||
            (changeset is not null && depth <= await ctx.Content.GetTreeDepthAsync(id, null, ct).ConfigureAwait(false)))
        {
            return;
        }
        if (depth > RoutePaths.MaxDepth)
        {
            throw Routing.TooDeep(id, id, "/parent");
        }
        if (await ctx.Content.IsTreeDeeperAsync(loaded.Entry.SiteId!, id, changeset, RoutePaths.MaxDepth - depth, ct).ConfigureAwait(false))
        {
            throw Routing.TooDeep(id, null, "/parent");
        }
    }

    /// <summary>Where a changeset's moves and creates put pages (a move over a create), as its tree has them (<c>sites.tree</c>).</summary>
    internal static async ValueTask<Dictionary<Guid, Guid?>> LayerParentsAsync(OperationContext ctx, Guid changeset, CancellationToken ct) =>
        LayerParents(await ctx.Content.GetChangesAsync(changeset, ct).ConfigureAwait(false));

    /// <summary><see cref="LayerParentsAsync"/> from a changeset's changes already read.</summary>
    internal static Dictionary<Guid, Guid?> LayerParents(IReadOnlyList<ChangeRow> changes)
    {
        var parents = new Dictionary<Guid, Guid?>();
        foreach (var change in changes
            .Where(c => c.Kind is ChangeKinds.Move or ChangeKinds.Create && c.Payload.ContainsKey("parent"))
            .OrderBy(c => c.Kind == ChangeKinds.Move))
        {
            parents[change.EntryId] = Guid.TryParse((string?)change.Payload["parent"], out var parent) ? parent : null;
        }
        return parents;
    }
}
