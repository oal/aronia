using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations.Access;
using Aronia.Problems;
using Aronia.Schema;

namespace Aronia.Operations.Entries;

/// <summary>
/// Grant limits for the entries an operation changes (docs/spec/09-security.md#grant-limits-m21, ADR 0033): where an
/// entry is in the layer written, and the executor's policy asked about it (<see cref="IOperationPolicy.AuthorizeEntries"/>)
/// for every permission the operation needs that limits narrow (<see cref="OperationContext.LimitPermissions"/>). The
/// domain core calls it from every path that writes or decides: draft writes (<see cref="EntryWrites.SaveDraftAsync"/>,
/// discards, forks), creates by their parent, moves at both ends (a route-anchoring reference changed by a write
/// included), deletes and restores, publishing (each entry at its place after the publish) and approving. An actor
/// without limited grants is never slowed down: nothing is read for it.
/// </summary>
internal static class EntryLimits
{
    /// <summary>How far up a chain is followed (pages above pages, anchors above anchors); deeper is cut off, and a cycle stops it.</summary>
    public const int MaxDepth = 256;

    /// <summary>
    /// Whether nothing needs checking: no permission limits narrow, or the actor holds each everywhere without limit (a
    /// grant with no limits, or every grant for an actor without limited grants; a missing permission is never skipped).
    /// </summary>
    public static bool Unlimited(OperationContext ctx, IReadOnlyList<string>? permissions = null)
    {
        var needed = permissions ?? ctx.LimitPermissions;
        return needed.Count == 0 || needed.All(ctx.Actor.HasPermissionEverywhere);
    }

    /// <summary>
    /// The permissions a draft write's check asks for: the operation's, and the field permissions its patch used
    /// (<see cref="OperationContext.FieldPermissionsWritten"/>, taken: the patch comes right before its write).
    /// </summary>
    public static IReadOnlyList<string> Take(OperationContext ctx)
    {
        if (ctx.FieldPermissionsWritten.Count == 0)
        {
            return ctx.LimitPermissions;
        }
        IReadOnlyList<string> permissions = [.. ctx.LimitPermissions.Union(ctx.FieldPermissionsWritten, StringComparer.Ordinal)];
        ctx.FieldPermissionsWritten.Clear();
        return permissions;
    }

    /// <summary>Refuses unless the actor may change the entry, as the layer it was loaded in has it, in these locales (null: the invariant part).</summary>
    public static async ValueTask RequireAsync(OperationContext ctx, LoadedEntry loaded, IReadOnlyList<string?> locales, CancellationToken ct,
        IReadOnlyList<string>? permissions = null)
    {
        if (Unlimited(ctx, permissions))
        {
            return;
        }
        Decide(ctx, [await PlaceAsync(ctx, loaded, locales, ct).ConfigureAwait(false)], permissions);
    }

    /// <summary>Refuses unless the actor may change the entry, as <paramref name="layer"/> has it.</summary>
    public static async ValueTask RequireAsync(OperationContext ctx, Guid entry, Guid? layer, IReadOnlyList<string?> locales, CancellationToken ct,
        IReadOnlyList<string>? permissions = null)
    {
        if (Unlimited(ctx, permissions))
        {
            return;
        }
        var loaded = await EntryLoader.LoadAsync(ctx, new EntryRef(entry), lockEntry: false, ct, includeDeleted: true, layer: layer).ConfigureAwait(false);
        Decide(ctx, [await PlaceAsync(ctx, loaded, locales, ct).ConfigureAwait(false)], permissions);
    }

    /// <summary>
    /// Refuses unless the actor may put a page under <paramref name="parent"/> in the layer: a move's other end. The place
    /// is judged by the parent's chain alone, so the root of a granted subtree can't be moved out by its grantee (it would
    /// still be "in" its own subtree wherever it went).
    /// </summary>
    public static async ValueTask RequireUnderAsync(OperationContext ctx, Guid entry, string? site, string type, string? createdBy, Guid? parent, Guid? layer,
        IReadOnlyList<string?> locales, CancellationToken ct, IReadOnlyList<string>? permissions = null)
    {
        if (Unlimited(ctx, permissions))
        {
            return;
        }
        var chain = parent is { } p ? await ChainAsync(ctx, p, layer, ct).ConfigureAwait(false) : [];
        Decide(ctx, [new EntryPlace(entry, site, type, locales, createdBy, chain)], permissions);
    }

    /// <summary>A move is checked at both ends (docs/spec/09-security.md#grant-limits-m21): the page where the layer has it, and under its new parent there.</summary>
    public static async ValueTask RequireMoveAsync(OperationContext ctx, LoadedEntry loaded, Guid? parent, CancellationToken ct)
    {
        if (Unlimited(ctx))
        {
            return;
        }
        var locales = All(loaded);
        await RequireAsync(ctx, loaded, locales, ct).ConfigureAwait(false);
        await RequireUnderAsync(ctx, loaded.Entry.Id, loaded.Entry.SiteId, loaded.Type.Key, loaded.Entry.CreatedBy.Id, parent, loaded.Layer, locales, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Making content more public (docs/spec/09-security.md#grant-limits-m21): <c>content.visibility</c> where each widening
    /// entry will be once the publish leaves it, a moved page judged under its new parent (the root of a granted subtree
    /// doesn't take its grant along).
    /// </summary>
    public static async ValueTask RequireWideningAsync(OperationContext ctx, IReadOnlyList<EntryOutcome> outcomes, CancellationToken ct)
    {
        IReadOnlyList<string> permissions = [Permissions.ContentVisibility];
        if (outcomes.Count == 0 || Unlimited(ctx, permissions))
        {
            return;
        }
        var places = new List<EntryPlace>();
        var reads = new ChainReads(ctx);
        await PrefetchAsync(ctx, outcomes, reads, ct).ConfigureAwait(false);
        foreach (var outcome in outcomes)
        {
            var after = await PlaceAsync(ctx, outcome.After, [null], ct, reads).ConfigureAwait(false);
            if (outcome.Before.CurrentParent != outcome.After.CurrentParent || outcome.Plan.Move is not null)
            {
                after = after with
                {
                    Chain = outcome.After.CurrentParent is { } parent ? await ChainAsync(ctx, parent, outcome.After.Layer, ct, reads: reads).ConfigureAwait(false) : [],
                };
            }
            places.Add(after);
        }
        Decide(ctx, places, permissions);
    }

    /// <summary>
    /// Refuses unless one of the actor's grants gives the permissions somewhere in the site, before a create looks at anything the
    /// site holds. It doesn't replace <see cref="RequireCreateAsync"/>: a grant narrowed further is judged there. An entry of no
    /// site is left to that check.
    /// </summary>
    public static void RequireSite(OperationContext ctx, string? site, IReadOnlyList<string>? permissions = null)
    {
        if (site is not null && !Unlimited(ctx, permissions)
            && ctx.Policy.AuthorizeSite(ctx.Actor, ctx.Operation, permissions ?? ctx.LimitPermissions, site) is { } refusal)
        {
            throw new ProblemException(refusal);
        }
    }

    /// <summary>
    /// Refuses unless the actor may create an entry of a type with these first values: a tree page by its parent, an
    /// anchored page by its anchor (a mount's page, or the entry its route reference names), anything else by itself.
    /// </summary>
    public static async ValueTask RequireCreateAsync(OperationContext ctx, Guid entry, string? site, ContentTypeSchema type, Guid? parent, JsonObject values, Guid? layer,
        IReadOnlyList<string?> locales, CancellationToken ct)
    {
        var permissions = Take(ctx);
        if (Unlimited(ctx, permissions))
        {
            return;
        }
        var chain = new List<Guid> { entry };
        if ((type.Route?.IsTree == true ? parent : await AnchorAsync(ctx, type, site, values, layer, new ChainReads(ctx), ct).ConfigureAwait(false)) is { } up)
        {
            chain.AddRange(await ChainAsync(ctx, up, layer, ct).ConfigureAwait(false));
        }
        Decide(ctx, [new EntryPlace(entry, site, type.Key, locales, ctx.Actor.Id, chain)], permissions);
    }

    /// <summary>
    /// A write that changes the reference a route takes its anchor from (an article's category) moves the entry: refuses
    /// unless the actor may change it at the new anchor too. Values are the entry's view after the write.
    /// </summary>
    public static async ValueTask RequireAnchorAsync(OperationContext ctx, LoadedEntry loaded, JsonObject before, JsonObject after, IReadOnlyList<string?> locales,
        CancellationToken ct)
    {
        if (Unlimited(ctx) || loaded.Type.Route?.Reference is not { } reference ||
            JsonNode.DeepEquals(before[reference.Field!], after[reference.Field!]))
        {
            return;
        }
        var chain = new List<Guid> { loaded.Entry.Id };
        if (RefId(after[reference.Field!]) is { } anchor)
        {
            chain.AddRange(await ChainAsync(ctx, anchor, loaded.Layer, ct).ConfigureAwait(false));
        }
        Decide(ctx, [new EntryPlace(loaded.Entry.Id, loaded.Entry.SiteId, loaded.Type.Key, locales, loaded.Entry.CreatedBy.Id, chain)]);
    }

    /// <summary>
    /// Publishing (docs/spec/09-security.md#grant-limits-m21): every entry at its place after the publish, a move's place
    /// before it too (where it is published, not where the changeset moves it), all named in one refusal; and a delete the
    /// publish carries out needs <c>content.delete</c> where the entry is, as <c>entries.delete</c> asks. Outcomes whose
    /// publish changes no part, lifecycle or place (a schema action's new routes) aren't asked about.
    /// </summary>
    public static async ValueTask RequirePublishAsync(OperationContext ctx, IReadOnlyList<EntryOutcome> outcomes, CancellationToken ct)
    {
        if (Unlimited(ctx, outcomes.Any(Deletes) ? [.. ctx.LimitPermissions, Permissions.ContentDelete] : null))
        {
            return;
        }
        if (DecidePublish(ctx, ctx.Actor, ctx.LimitPermissions, await PublishPlacesAsync(ctx, outcomes, ct).ConfigureAwait(false)) is { } refusal)
        {
            throw new ProblemException(refusal);
        }
    }

    /// <summary>
    /// <see cref="RequirePublishAsync"/> for entries published together, each refused on its own: those the actor may not publish
    /// where the publish leaves them, with the refusal. The chains are read for all of them at once.
    /// </summary>
    public static async ValueTask<IReadOnlyList<(Guid Entry, Problem Refusal)>> RefusedPublishesAsync(OperationContext ctx, IReadOnlyList<EntryOutcome> outcomes, CancellationToken ct)
    {
        if (Unlimited(ctx))
        {
            return [];
        }
        var refused = new List<(Guid, Problem)>();
        var reads = new ChainReads(ctx);
        await PrefetchAsync(ctx, outcomes, reads, ct).ConfigureAwait(false);
        foreach (var outcome in outcomes)
        {
            if (DecidePublish(ctx, ctx.Actor, ctx.LimitPermissions, await PublishPlacesAsync(ctx, [outcome], ct, reads).ConfigureAwait(false)) is { } refusal)
            {
                refused.Add((outcome.After.Entry.Id, refusal));
            }
        }
        return refused;
    }

    /// <summary><see cref="RequireAsync(OperationContext, LoadedEntry, IReadOnlyList{string?}, CancellationToken, IReadOnlyList{string}?)"/> for several entries, each refused on its own, with their chains read at once.</summary>
    public static async ValueTask<IReadOnlyList<(Guid Entry, Problem Refusal)>> RefusedAsync(OperationContext ctx, IReadOnlyList<(LoadedEntry Entry, IReadOnlyList<string?> Locales)> entries,
        CancellationToken ct)
    {
        if (entries.Count == 0 || Unlimited(ctx))
        {
            return [];
        }
        var refused = new List<(Guid, Problem)>();
        var reads = new ChainReads(ctx);
        var starts = new List<(Guid, Guid?)>();
        foreach (var (entry, _) in entries)
        {
            if (await UpAsync(ctx, entry, reads, ct).ConfigureAwait(false) is { } up)
            {
                starts.Add((up, entry.Layer));
            }
        }
        await reads.PrefetchAsync(starts, ct).ConfigureAwait(false);
        foreach (var (entry, locales) in entries)
        {
            var place = await PlaceAsync(ctx, entry, locales, ct, reads).ConfigureAwait(false);
            if (ctx.Policy.AuthorizeEntries(ctx.Actor, ctx.Operation, ctx.LimitPermissions, [place]) is { } refusal)
            {
                refused.Add((entry.Entry.Id, refusal));
            }
        }
        return refused;
    }

    /// <summary>
    /// The policy's answer for a publish judged at <paramref name="places"/>: <paramref name="permissions"/> at every place,
    /// and <c>content.delete</c> where the publish deletes an entry. Approval counting asks it for the approver.
    /// </summary>
    public static Problem? DecidePublish(OperationContext ctx, Actor actor, IReadOnlyList<string> permissions, PublishPlaces places)
    {
        var all = places.All.Count > 0 ? ctx.Policy.AuthorizeEntries(actor, ctx.Operation, permissions, places.All) : null;
        return all ?? (places.Deleted.Count > 0 && !permissions.Contains(Permissions.ContentDelete, StringComparer.Ordinal)
            ? ctx.Policy.AuthorizeEntries(actor, ctx.Operation, [Permissions.ContentDelete], places.Deleted)
            : null);
    }

    private static bool Deletes(EntryOutcome outcome) => outcome.Plan.Lifecycle == "deleted";

    /// <summary>Whether a publish changes nothing its actor is asked about: an entry with nothing to publish, or whose routes alone are computed again.</summary>
    internal static bool Unasked(EntryPlan plan) =>
        plan.IsEmpty || (plan.Reroute && plan.Publish.Count == 0 && plan.Unpublish.Count == 0 && plan.Lifecycle is null && !plan.Create && plan.Move is null
            && plan.PublishUntilChanges.Count == 0);

    /// <summary>
    /// Reads the chains <see cref="PublishPlacesAsync"/> and <see cref="RequireWideningAsync"/> follow for all of these entries at once. One it doesn't foresee is
    /// still read when it is followed.
    /// </summary>
    public static async ValueTask PrefetchAsync(OperationContext ctx, IEnumerable<EntryOutcome> outcomes, ChainReads reads, CancellationToken ct)
    {
        var starts = new List<(Guid, Guid?)>();
        foreach (var outcome in outcomes.Where(o => !Unasked(o.Plan)))
        {
            var (before, after) = (outcome.Before, outcome.After);
            if (await UpAsync(ctx, after, reads, ct).ConfigureAwait(false) is { } up)
            {
                starts.Add((up, after.Layer));
            }
            if (PublishedAnchor(ctx, before) is { } from)
            {
                starts.Add((from, null));
            }
            if (outcome.Plan.Move is not null || before.CurrentParent != after.CurrentParent)
            {
                starts.Add((before.Entry.Id, null));
            }
        }
        await reads.PrefetchAsync(starts, ct).ConfigureAwait(false);
    }

    /// <summary>The entry a page's route reference names as it is published (an article's category); null when it has none, or was never published.</summary>
    private static Guid? PublishedAnchor(OperationContext ctx, LoadedEntry before)
    {
        if (before.Type.Route?.Reference is not { } reference || before.Invariant.Part.FirstPublishedAt is null)
        {
            return null;
        }
        var siteLocale = before.Entry.SiteId is { } site ? ctx.Schema.FindSite(site)?.DefaultLocale : null;
        return RefId(Publishing.PublishedValues(before, siteLocale ?? Storage.PartRow.Invariant)[reference.Field!]);
    }

    /// <summary>
    /// The places a publish is judged at: every entry where it leaves it, a moved page where it was, and the entries it deletes. The chains are read for all
    /// of them at once, unless <paramref name="reads"/> has them already.
    /// </summary>
    public static async ValueTask<PublishPlaces> PublishPlacesAsync(OperationContext ctx, IReadOnlyList<EntryOutcome> outcomes, CancellationToken ct, ChainReads? reads = null)
    {
        if (reads is null)
        {
            reads = new ChainReads(ctx);
            await PrefetchAsync(ctx, outcomes, reads, ct).ConfigureAwait(false);
        }
        var places = new List<EntryPlace>();
        var deleted = new List<EntryPlace>();
        foreach (var outcome in outcomes)
        {
            var plan = outcome.Plan;
            if (Unasked(plan))
            {
                continue;
            }
            var locales = plan.Publish.Concat(plan.Unpublish).Select(p => p.IsInvariant ? null : p.Locale)
                .Concat(plan.PublishUntilChanges.Keys.Select(LocaleOf)).ToList();
            if (plan.Lifecycle is not null || plan.Create || plan.Move is not null || plan.Changes.Count > 0 || locales.Count == 0)
            {
                locales.Add(null);
            }
            locales = [.. locales.Distinct()];
            var after = await PlaceAsync(ctx, outcome.After, locales, ct, reads).ConfigureAwait(false);
            if (PublishedAnchor(ctx, outcome.Before) is { } from && from != await UpAsync(ctx, outcome.After, reads, ct).ConfigureAwait(false))
            {
                // A publish that changes the reference a route hangs from (an article's category) moves the entry: judged
                // where it is published too (M21-B's verification; a move is checked at both ends).
                var before = outcome.Before;
                places.Add(new EntryPlace(before.Entry.Id, before.Entry.SiteId, before.Type.Key, locales, before.Entry.CreatedBy.Id,
                    [before.Entry.Id, .. await ChainAsync(ctx, from, null, ct, reads: reads).ConfigureAwait(false)]));
            }
            if (outcome.Before.CurrentParent != outcome.After.CurrentParent || plan.Move is not null)
            {
                // A move is judged where the page was, and under its new parent (that parent's chain: the root of a
                // granted subtree doesn't take its grant along).
                places.Add(await OriginAsync(ctx, outcome.Before, locales, reads, ct).ConfigureAwait(false));
                after = after with
                {
                    Chain = outcome.After.CurrentParent is { } parent ? await ChainAsync(ctx, parent, outcome.After.Layer, ct, reads: reads).ConfigureAwait(false) : [],
                };
            }
            places.Add(after);
            if (Deletes(outcome))
            {
                deleted.Add(after);
            }
        }
        return new PublishPlaces(places, deleted);
    }

    /// <summary>
    /// Where a page a publish moves was: a changeset that records a move has the page at its destination in its own layer
    /// (the loader puts the move in its placement), so the origin is the page as the shared draft has it (its published
    /// placement, else its drafted place), as a publish leaves it until then (M21-B's review).
    /// </summary>
    private static async ValueTask<EntryPlace> OriginAsync(OperationContext ctx, LoadedEntry before, IReadOnlyList<string?> locales, ChainReads reads, CancellationToken ct)
    {
        // One created in this changeset has no place outside it, so where the changeset puts it is all there is. One of a site the
        // actor doesn't read isn't found: its site alone refuses it, wherever it is.
        var origin = before.Moved && before.Layer is not null && before.Entry.CreatedIn is null
            ? await reads.FindAsync(before.Entry.Id, null, ct).ConfigureAwait(false) ?? before
            : before;
        return await PlaceAsync(ctx, origin, locales, ct, reads).ConfigureAwait(false);
    }

    /// <summary>The content permissions <see cref="RightsAsync"/> reports.</summary>
    public static IReadOnlyList<string> Reported { get; } =
        [Permissions.ContentWrite, Permissions.ContentPublish, Permissions.ContentDelete, Permissions.ContentVisibility, Permissions.ChangesetsApprove];

    /// <summary>
    /// What the actor's grants let it do with an entry where the layer read has it (docs/spec/13-admin.md#permissions-in-the-admin,
    /// M21-B): the content permissions for the variant read and for the invariant part, decided by the same place and
    /// policy the writes ask (<see cref="PlaceAsync"/>, <see cref="IOperationPolicy.AuthorizeEntries"/>). Null for an actor
    /// without a limited grant (its permissions then hold everywhere: nothing is read). A convenience for hiding what would
    /// be refused; every write is still checked. <paramref name="chains"/> keeps chains read for one request (a tree page's
    /// siblings share theirs). <paramref name="reads"/> keeps entries read for one request (a list's items share them).
    /// </summary>
    public static async ValueTask<EntryRights?> RightsAsync(OperationContext ctx, LoadedEntry loaded, string? locale, CancellationToken ct,
        Dictionary<Guid, IReadOnlyList<Guid>>? chains = null, ChainReads? reads = null)
    {
        if (!ctx.Actor.Limited)
        {
            return null;
        }
        var chain = new List<Guid> { loaded.Entry.Id };
        reads ??= new ChainReads(ctx);
        if (await UpAsync(ctx, loaded, reads, ct).ConfigureAwait(false) is { } up)
        {
            chain.AddRange(await ChainAsync(ctx, up, loaded.Layer, ct, chains, reads).ConfigureAwait(false));
        }
        var invariant = new EntryPlace(loaded.Entry.Id, loaded.Entry.SiteId, loaded.Type.Key, [null], loaded.Entry.CreatedBy.Id, chain);
        var variant = locale is not null && loaded.Type.HasVariants ? invariant with { Locales = [locale] } : invariant;
        IReadOnlyList<string> Allowed(EntryPlace place) =>
            [.. Reported.Where(p => ctx.Actor.HasPermission(p) && ctx.Policy.AuthorizeEntries(ctx.Actor, ctx.Operation, [p], [place]) is null)];
        var matchedItems = await MatchedWrites.MayChangeItemsAsync(ctx, loaded, locale, ct).ConfigureAwait(false);
        // A copy hangs where the original does, and is the actor's own (DuplicateEntryHandler); the invariant part asks the most.
        var copy = new EntryPlace(Guid.Empty, loaded.Entry.SiteId, loaded.Type.Key, [null], ctx.Actor.Id, [Guid.Empty, .. chain.Skip(1)]);
        // A source two visibility requirements hold can't be duplicated: an entry's own visibility names only one requirement.
        var duplicate = !loaded.Type.IsSingleton && Allowed(copy).Contains(Permissions.ContentWrite)
            && (await LayerVisibility.EffectiveAsync(ctx, loaded, ct, includeLastLive: true, reads).ConfigureAwait(false)).Requirements.Count <= 1;
        return new EntryRights(Allowed(variant), Allowed(invariant), matchedItems) { Duplicate = duplicate };
    }

    /// <summary>
    /// Where the actor may make a new entry of a type in a site (null: of no site), by the place and policy a create asks
    /// (<see cref="RequireCreateAsync"/>), in a layer (null: the shared drafts): a page of the tree under some pages, a mounted one where its mount page is, one whose
    /// address begins at an entry it names under some of those. Null for an actor without a limited grant. A convenience, as <see cref="RightsAsync"/> is.
    /// </summary>
    public static async ValueTask<CreatePlace?> CreatePlaceAsync(OperationContext ctx, ContentTypeSchema type, string? site, Guid? layer, ChainReads reads, CancellationToken ct)
    {
        if (ctx.Actor.Grants is not { } grants)
        {
            return null;
        }
        // The invariant part asks the most: a grant that covers it covers every locale.
        bool May(IReadOnlyList<Guid> above) => ctx.Policy.AuthorizeEntries(ctx.Actor, ctx.Operation, [Permissions.ContentWrite],
            [new EntryPlace(Guid.Empty, site, type.Key, [null], ctx.Actor.Id, [Guid.Empty, .. above])]) is null;
        if (May([]))
        {
            return new CreatePlace(true, []);
        }
        var subtrees = grants.Select(g => g.Limits.Subtree).OfType<Guid>().Distinct().Where(id => May([id])).ToList();
        if (subtrees.Count == 0 || site is null || type.Route is not { } route)
        {
            return new CreatePlace(false, []);
        }
        if (!route.IsTree && route.Reference is null)
        {
            var mounted = await AnchorAsync(ctx, type, site, [], layer, reads, ct).ConfigureAwait(false) is { } page &&
                May(await ChainAsync(ctx, page, layer, ct, reads: reads).ConfigureAwait(false));
            return new CreatePlace(mounted, []);
        }
        var under = new List<Guid>();
        foreach (var id in subtrees)
        {
            if (await reads.FindAsync(id, layer, ct).ConfigureAwait(false) is { Entry.Lifecycle: "active" } page && page.Entry.SiteId == site && (!route.IsTree || TakesBelow(ctx.Schema, page.Type, type, site)))
            {
                under.Add(id);
            }
        }
        return new CreatePlace(false, under);
    }

    /// <summary>Whether the tree rules let a page of a type go right under another, or under a page that may be made there.</summary>
    private static bool TakesBelow(ContentSchema schema, ContentTypeSchema above, ContentTypeSchema type, string site)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { above.Key };
        var next = new Queue<ContentTypeSchema>([above]);
        while (next.TryDequeue(out var at))
        {
            if (at.AllowsChild(type))
            {
                return true;
            }
            foreach (var child in schema.Types.Where(t => !t.Retired && t.AllowedIn(site) && at.AllowsChild(t) && seen.Add(t.Key)))
            {
                next.Enqueue(child);
            }
        }
        return false;
    }

    /// <summary>Asks the executor's policy, and throws its refusal.</summary>
    public static void Decide(OperationContext ctx, IReadOnlyList<EntryPlace> places, IReadOnlyList<string>? permissions = null)
    {
        if (places.Count > 0 && ctx.Policy.AuthorizeEntries(ctx.Actor, ctx.Operation, permissions ?? ctx.LimitPermissions, places) is { } refusal)
        {
            throw new ProblemException(refusal);
        }
    }

    /// <summary>Where an entry is, as the layer it was loaded in has it, for the locales an operation touches.</summary>
    public static async ValueTask<EntryPlace> PlaceAsync(OperationContext ctx, LoadedEntry loaded, IReadOnlyList<string?> locales, CancellationToken ct, ChainReads? reads = null)
    {
        reads ??= new ChainReads(ctx);
        var chain = new List<Guid> { loaded.Entry.Id };
        if (await UpAsync(ctx, loaded, reads, ct).ConfigureAwait(false) is { } up)
        {
            chain.AddRange(await ChainAsync(ctx, up, loaded.Layer, ct, reads: reads).ConfigureAwait(false));
        }
        return new EntryPlace(loaded.Entry.Id, loaded.Entry.SiteId, loaded.Type.Key, locales, loaded.Entry.CreatedBy.Id, chain);
    }

    /// <summary>
    /// Where many entries are in the shared drafts, deleted ones included, by the same rules as <see cref="PlaceAsync"/> but
    /// read in bulk: everything one step up is read at once, and a placed page's ancestors come from its placement, so the
    /// reads follow how deep addresses hang under other entries. An entry that doesn't exist, or exists only in a changeset, is left out.
    /// </summary>
    public static async ValueTask<IReadOnlyDictionary<Guid, (EntryPlace Place, bool HasVariants)>> PlacesAsync(OperationContext ctx, IReadOnlyCollection<Guid> entries,
        CancellationToken ct)
    {
        var loaded = new Dictionary<Guid, LoadedEntry?>();
        var ups = new Dictionary<Guid, Guid?>();
        var mounts = new Dictionary<(string Site, string Type), Guid?>();
        var reads = new ChainReads(ctx);
        var next = entries.ToHashSet();
        for (var depth = 0; next.Count > 0 && depth < MaxDepth; depth++)
        {
            var inputs = await ctx.Content.GetEntryInputsAsync(next, ct).ConfigureAwait(false);
            var read = new List<LoadedEntry>();
            foreach (var id in next)
            {
                loaded[id] = null;
                if (!inputs.TryGetValue(id, out var input) || input.Entry.CreatedIn is not null)
                {
                    continue;
                }
                try
                {
                    var entry = EntryLoader.Load(ctx, input, null);
                    loaded[id] = entry;
                    read.Add(entry);
                }
                catch (ProblemException ex) when (ex.Problem.Code is ProblemCode.NotFound or ProblemCode.Unavailable)
                {
                }
            }
            next = [];
            foreach (var entry in read)
            {
                if (entry.Type.Route is { Mount: { } mount, IsTree: false } && entry.Entry.SiteId is { } site && !mounts.ContainsKey((site, entry.Type.Key)))
                {
                    mounts[(site, entry.Type.Key)] = await AnchorAsync(ctx, entry.Type, site, [], null, reads, ct).ConfigureAwait(false);
                }
                var up = entry.Type.Route is { Mount: not null, IsTree: false }
                    ? entry.Entry.SiteId is { } at ? mounts[(at, entry.Type.Key)] : null
                    : await UpAsync(ctx, entry, reads, ct).ConfigureAwait(false);
                ups[entry.Entry.Id] = up;
                if (entry.Type.Route?.IsTree == true && entry.Placement is { } placement)
                {
                    // Every page above it, root first, as its placement has them: nothing more to read for a chain of pages.
                    var above = placement.Ancestors;
                    for (var i = 0; i < above.Count; i++)
                    {
                        ups.TryAdd(above[i], i == 0 ? null : above[i - 1]);
                    }
                }
                if (up is { } id && !ups.ContainsKey(id) && !loaded.ContainsKey(id))
                {
                    next.Add(id);
                }
            }
            next.RemoveWhere(ups.ContainsKey);
        }
        var result = new Dictionary<Guid, (EntryPlace, bool)>();
        foreach (var id in entries)
        {
            if (loaded.GetValueOrDefault(id) is not { } entry)
            {
                continue;
            }
            var chain = new List<Guid>();
            var seen = new HashSet<Guid>();
            for (Guid? at = id; at is { } step && seen.Add(step) && chain.Count < MaxDepth; at = ups.GetValueOrDefault(step))
            {
                chain.Add(step);
            }
            result[id] = (new EntryPlace(id, entry.Entry.SiteId, entry.Type.Key, [null], entry.Entry.CreatedBy.Id, chain), entry.Type.HasVariants);
        }
        return result;
    }

    /// <summary>
    /// An entry's chain in a layer: the entry, then what its route hangs under, up to a root: a tree page's parent (its
    /// placement, as a changeset moves it, else its drafted place), a mounted page's mount page, a reference prefix's
    /// referenced entry. An entry that can't be read in the layer ends the chain.
    /// </summary>
    public static async ValueTask<IReadOnlyList<Guid>> ChainAsync(OperationContext ctx, Guid start, Guid? layer, CancellationToken ct,
        Dictionary<Guid, IReadOnlyList<Guid>>? known = null, ChainReads? reads = null)
    {
        reads ??= new ChainReads(ctx);
        if (known is not null && known.TryGetValue(start, out var cached))
        {
            return cached;
        }
        var chain = new List<Guid>();
        var seen = new HashSet<Guid>();
        Guid? next = start;
        while (next is { } id && seen.Add(id) && chain.Count < MaxDepth)
        {
            if (known is not null && known.TryGetValue(id, out var rest))
            {
                chain.AddRange(rest.Where(r => r == id || !seen.Contains(r)).Take(MaxDepth - chain.Count));
                break;
            }
            chain.Add(id);
            if (await reads.FindAsync(id, layer, ct).ConfigureAwait(false) is not { } loaded)
            {
                break;
            }
            next = await UpAsync(ctx, loaded, reads, ct).ConfigureAwait(false);
        }
        if (known is not null)
        {
            // Every suffix is the chain of its first entry (in this layer, for this read).
            for (var i = 0; i < chain.Count; i++)
            {
                known.TryAdd(chain[i], chain[i..]);
            }
        }
        return chain;
    }

    /// <summary>What an entry's route hangs under in its layer (null for a root page, or an entry without an anchored route).</summary>
    public static async ValueTask<Guid?> UpAsync(OperationContext ctx, LoadedEntry loaded, ChainReads reads, CancellationToken ct)
    {
        if (loaded.Type.Route is not { } route)
        {
            return null;
        }
        if (route.IsTree)
        {
            return loaded.CurrentParent;
        }
        var locale = loaded.Entry.SiteId is { } site ? ctx.Schema.FindSite(site)?.DefaultLocale : null;
        return await AnchorAsync(ctx, loaded.Type, loaded.Entry.SiteId, loaded.CurrentFields(locale), loaded.Layer, reads, ct).ConfigureAwait(false);
    }

    /// <summary>The entry an anchored route hangs under: a mount's page (its site settings' field, in the layer), or the entry its route reference names.</summary>
    private static async ValueTask<Guid?> AnchorAsync(OperationContext ctx, ContentTypeSchema type, string? site, JsonObject values, Guid? layer, ChainReads reads, CancellationToken ct)
    {
        if (type.Route?.Reference is { } reference)
        {
            return RefId(values[reference.Field!]);
        }
        return type.Route?.Mount is { } mount && site is not null &&
            await reads.FindSettingsAsync(mount.SettingsType!, site, layer, ct).ConfigureAwait(false) is { } settings
            ? RefId(settings.CurrentFields(ctx.Schema.FindSite(site)?.DefaultLocale)[mount.Field!])
            : null;
    }

    private static Guid? RefId(JsonNode? value) =>
        value is JsonObject reference && Guid.TryParse((string?)reference["id"], out var id) ? id : null;

    /// <summary>A part's locale as grant limits see it: null for the invariant part.</summary>
    public static string? LocaleOf(string locale) => locale == Storage.PartRow.Invariant ? null : locale;

    /// <summary>The locales a write to a part touches: null for the invariant part.</summary>
    public static IReadOnlyList<string?> Of(PartState part) => [part.IsInvariant ? null : part.Locale];

    /// <summary>Every part of an entry: deleting, restoring or moving it touches the invariant part and every variant.</summary>
    public static IReadOnlyList<string?> All(LoadedEntry loaded) => [null, .. loaded.Variants.Keys];
}

/// <summary>
/// The content permissions an actor's grants give for one entry where the layer read has it (M21-B): for the variant read
/// (<see cref="Variant"/>; the same as <see cref="Invariant"/> for an entry without variants) and for its invariant part
/// (<see cref="Invariant"/>: fields shared by every locale, its place, deleting and moving it).
/// </summary>
public sealed record EntryRights(IReadOnlyList<string> Variant, IReadOnlyList<string> Invariant, bool MatchedItems)
{
    /// <summary>Whether they let the actor make a copy of the entry, which <c>entries.duplicate</c> puts beside it.</summary>
    public bool Duplicate { get; init; }
}

/// <summary>
/// Where an actor with a limited grant may make a new entry of a type in a site (<see cref="EntryLimits.CreatePlaceAsync"/>): <paramref name="Anywhere"/>,
/// or only under the pages <paramref name="Under"/> names (right under one, or further down). Neither: nowhere.
/// </summary>
public sealed record CreatePlace(bool Anywhere, IReadOnlyList<Guid> Under);

/// <summary>The places a publish is judged at (<see cref="EntryLimits.PublishPlacesAsync"/>): every one, and those of the entries it deletes.</summary>
internal sealed record PublishPlaces(IReadOnlyList<EntryPlace> All, IReadOnlyList<EntryPlace> Deleted);
