using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Events;
using Aronia.Json;
using Aronia.Operations.Access;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Changesets;

/// <summary>Builds changeset views and diffs from storage.</summary>
internal static class ChangesetViews
{
    public static async ValueTask<ChangesetView> BuildAsync(OperationContext ctx, ChangesetRow row, CancellationToken ct)
    {
        var drafts = await ctx.Content.GetChangesetDraftsAsync(row.Id, ct).ConfigureAwait(false);
        var changes = await ctx.Content.GetChangesAsync(row.Id, ct).ConfigureAwait(false);
        var entries = new List<ChangesetEntry>();
        var ids = drafts.Select(d => d.EntryId).Concat(changes.Select(c => c.EntryId)).Distinct().Order().ToList();
        // Every entry read in a fixed number of statements (a changeset can hold hundreds).
        var inputs = await EntryLoader.SummaryInputsAsync(ctx, ids, ct).ConfigureAwait(false);
        foreach (var id in ids)
        {
            if (!inputs.TryGetValue(id, out var input))
            {
                continue;
            }
            var entry = input.Entry;
            var created = changes.Any(c => c.EntryId == id && c.Kind == ChangeKinds.Create);
            if (!ctx.Actor.ReadsSite(entry.SiteId))
            {
                // Named, as in a diff: what it changes isn't shown (docs/spec/09-security.md#grant-limits-m21).
                entries.Add(new ChangesetEntry(id, entry.Type, null, created, [], []) { Unreadable = true });
                continue;
            }
            var title = Title(ctx, input, row);
            entries.Add(new ChangesetEntry(id, entry.Type, title,
                created,
                [.. drafts.Where(d => d.EntryId == id).Select(d => new ChangesetPart(d.Locale.Length == 0 ? null : d.Locale, d.Revision, d.ChangedFields, d.Conflicts))],
                [.. changes.Where(c => c.EntryId == id && c.Kind != ChangeKinds.Create).Select(c => new ChangesetChange(c.Kind, c.Locale))]));
        }
        var done = row.State is ChangesetStates.Published or ChangesetStates.Abandoned;
        var hash = done && row.ContentHash is { } stored
            ? stored
            : await ChangesetRules.ContentHashAsync(ctx, row.Id, drafts, changes, inputs, ct).ConfigureAwait(false);
        var review = await ChangesetReviews.ViewAsync(ctx, row, hash, ct).ConfigureAwait(false);
        var names = await ActorNames.LoadAsync(ctx, [row.Owner.Id], ct).ConfigureAwait(false);
        var sites = await ctx.Content.GetChangesetSitesAsync([row.Id], ct).ConfigureAwait(false);
        bool? mayRename = ctx.Actor.Limited && ChangesetStates.Writable.Contains(row.State)
            ? await ChangesetAccess.MayRenameAsync(ctx, row, ct).ConfigureAwait(false)
            : null;
        var (publishAt, wantedPublishAt) = ChangesetRules.ShownTimes(row);
        return new ChangesetView
        {
            MayRename = mayRename,
            Sites = [.. sites.Select(s => s.Site)],
            Id = row.Id,
            Title = row.Title,
            Description = row.Description,
            Kind = row.Kind,
            State = ChangesetReviews.ShownState(row.State, review),
            Owner = names.View(row.Owner),
            PublishAt = publishAt,
            WantedPublishAt = wantedPublishAt,
            Version = row.Version,
            ContentHash = hash,
            CreatedAt = row.CreatedAt,
            UpdatedAt = row.UpdatedAt,
            PublishedAt = row.PublishedAt,
            Failure = await ChangesetAccess.ShownProblemAsync(ctx, row.Failure, ct).ConfigureAwait(false),
            Entries = entries,
            Conflicts = entries.Sum(e => e.Parts.Sum(p => p.Conflicts.Count)),
            Review = review,
        };
    }

    private static string? Title(OperationContext ctx, EntryInputs input, ChangesetRow row) =>
        EntryLoader.TitleIn(ctx, input, row.State is ChangesetStates.Published or ChangesetStates.Abandoned ? null : row.Id);

    public static ChangesetSummary Summary(ChangesetRow row, ActorNames names)
    {
        var (publishAt, wantedPublishAt) = ChangesetRules.ShownTimes(row);
        return new(row.Id, row.Title, row.Kind, row.State, names.View(row.Owner), publishAt, wantedPublishAt, row.Version,
            row.CreatedAt, row.UpdatedAt, row.PublishedAt);
    }

    /// <summary>Resolves a list of part names (<c>invariant</c> or a locale) for an entry.</summary>
    public static List<PartState> ResolveParts(OperationContext ctx, LoadedEntry loaded, IReadOnlyList<string>? names, Func<PartState, bool> byDefault)
    {
        if (names is null)
        {
            return [.. loaded.AllParts.Where(byDefault)];
        }
        var parts = new List<PartState>();
        foreach (var name in names.Distinct(StringComparer.Ordinal))
        {
            if (name == "invariant")
            {
                parts.Add(loaded.Invariant);
                continue;
            }
            if (!loaded.Type.HasVariants)
            {
                throw Fail.Usage(UsageReason.BadInput, $"'{loaded.Type.Key}' has no localized fields, so its only part is \"invariant\".", "Leave out 'parts'.");
            }
            EntryLoader.ResolveLocale(ctx, loaded.Entry, loaded.Type, name);
            parts.Add(loaded.Variant(name)
                ?? throw Fail.Usage(UsageReason.BadInput, $"The entry has no '{name}' variant.", "Add the variant first (entries.addLocale), or write to the locale in the changeset."));
        }
        return parts;
    }
}

internal sealed class CreateChangesetHandler : IOperationHandler<CreateChangeset, ChangesetView>
{
    public async ValueTask<ChangesetView> Handle(CreateChangeset op, OperationContext ctx, CancellationToken ct)
    {
        var id = op.Id ?? ctx.NewId();
        if (await ctx.Content.GetChangesetAsync(id, ct).ConfigureAwait(false) is not null)
        {
            throw Fail.Conflict(ConflictReason.ConcurrentChange, $"A changeset with the id '{id}' already exists.", "Leave out 'id' to have one generated.");
        }
        var row = new ChangesetRow(id, op.Title.Trim(), op.Description, op.Kind ?? ChangesetKinds.Named, ctx.Actor.ToRef(), null, ChangesetStates.Open,
            null, null, null, null, 1, ctx.Now, ctx.Now, null);
        await ctx.Content.InsertChangesetAsync(row, ct).ConfigureAwait(false);
        ChangesetRules.EmitCreated(ctx, row);
        return await ChangesetViews.BuildAsync(ctx, row, ct).ConfigureAwait(false);
    }
}

internal sealed class GetChangesetHandler : IOperationHandler<GetChangeset, ChangesetView>
{
    public async ValueTask<ChangesetView> Handle(GetChangeset op, OperationContext ctx, CancellationToken ct)
    {
        var changeset = await ChangesetRules.GetAsync(ctx, op.Changeset, ct).ConfigureAwait(false);
        var view = await ChangesetViews.BuildAsync(ctx, changeset, ct).ConfigureAwait(false);
        return view.State is ChangesetStates.Open or ChangesetStates.InReview &&
            await ChangesetAccess.MayWorkAsync(ctx, changeset, typeof(RequestChangesetReview), ct).ConfigureAwait(false)
            ? view with { Review = view.Review with { Approvers = await ApproverNames.OfAsync(ctx, changeset, ct).ConfigureAwait(false) } }
            : view;
    }
}

internal sealed class ListChangesetsHandler(IOperationPolicy policy, OperationCatalog catalog) : IOperationHandler<ListChangesets, ChangesetList>
{
    /// <summary>
    /// The most changesets one call with <c>awaitingMyReview</c> looks at: the largest page, so any limit can still be
    /// filled. A page with fewer rows, or none, may still have a <c>next</c>.
    /// </summary>
    internal const int MostLookedAt = 200;

    public async ValueTask<ChangesetList> Handle(ListChangesets op, OperationContext ctx, CancellationToken ct)
    {
        // Waiting for my review: in review, not written to by me (in the query), and I may approve (the approve gate's rules).
        var awaiting = op.AwaitingMyReview == true;
        if (awaiting)
        {
            if (!await ChangesetReviews.MayApproveAsync(ctx.Actor, policy, catalog, ct).ConfigureAwait(false))
            {
                return new ChangesetList([], null);
            }
            op = op with { State = ChangesetStates.InReview };
        }
        string? Who(string? value) => value is null ? null : value.Trim() == "me" ? ctx.Actor.Id : value.Trim();
        var byPublishAt = op.Sort == "publishAt";
        if (op.Site is { } site && ctx.Schema.FindSite(site.Trim()) is null)
        {
            throw Fail.Usage(UsageReason.BadInput, $"There is no site '{site}'.", $"The sites are: {ctx.SiteIds}.",
                [new ProblemError("/site", "badInput", $"There is no site '{site}'")]);
        }
        var filter = new ChangesetListFilter(Who(op.Owner), Who(op.Author), awaiting ? ctx.Actor.ToRef() : null)
        {
            ByPublishAt = byPublishAt,
            AuthorClient = op.AuthorClient?.Trim(),
            Site = op.Site?.Trim(),
            Audience = ChangesetAccess.AudienceOf(ctx.Actor),
        };
        DateTimeOffset Key(ChangesetRow row) => byPublishAt ? row.PublishAt!.Value : row.UpdatedAt;
        // The state shown is the one get, diff and the publish gate agree on: an approved changeset whose approval doesn't
        // count any more (its approver disabled, or no longer holding changesets.approve) lists as in_review, and is what
        // ?state=in_review finds rather than ?state=approved. (A revoke voids an approval and moves the changeset itself.)
        var review = op.State is ChangesetStates.Approved or ChangesetStates.InReview;
        var limit = op.Limit ?? 50;
        // finished=false reads every state under way, approved and in_review both: whichever of the two a row shows, it is asked for.
        IReadOnlyCollection<string>? states = op.State is { } state ? review ? [ChangesetStates.Approved, ChangesetStates.InReview] : [state]
            : op.Finished is { } finished ? finished ? ChangesetStates.Finished : ChangesetStates.Unfinished
            : null;
        var rows = new List<ChangesetRow>();
        var after = op.After is { } position ? ListPosition.Parse(position) : null;
        // With awaitingMyReview, one call looks at no more than MostLookedAt changesets, however few the actor covers: a
        // page may then be short or empty and still have a next.
        var left = awaiting ? MostLookedAt : int.MaxValue;
        ChangesetRow? lastLooked = null;
        // For approved and in_review the stored state isn't the whole answer (an approval may have stopped counting), so the
        // rows are read page by page, newest first, until the page holds `limit` that show the asked-for state; each page's
        // states take a few queries (ShownStatesAsync), not a view per row.
        while (rows.Count < limit)
        {
            var ask = awaiting ? Math.Min(Math.Max(limit, 50), left) : review ? Math.Max(limit, 50) : limit;
            var page = await ctx.Content.ListChangesetsAsync(states, op.Kind, ask, ct, after, filter).ConfigureAwait(false);
            if (page.Count > 0)
            {
                lastLooked = page[^1];
                left -= page.Count;
            }
            var shown = await ChangesetReviews.ShownStatesAsync(ctx, page, ct).ConfigureAwait(false);
            var others = awaiting ? await ChangesetReviews.NotCoveredAsync(ctx, [.. page.Where(r => shown[r.Id] == op.State)], ct).ConfigureAwait(false) : null;
            foreach (var row in page)
            {
                if (rows.Count < limit && (!review || shown[row.Id] == op.State) && others?.Contains(row.Id) != true)
                {
                    rows.Add(row with { State = shown[row.Id] });
                }
            }
            if (!review || page.Count < ask || (awaiting && left <= 0))
            {
                break;
            }
            after = (Key(page[^1]), page[^1].Id);
        }
        // Who wrote to each and when a review was last asked for: two queries for the page (the review list shows both).
        var ids = rows.Select(r => r.Id).ToList();
        var authors = (await ctx.Content.GetAuthorsAsync(ids, ct).ConfigureAwait(false)).ToLookup(a => a.ChangesetId);
        var requests = await ctx.Content.GetLastReviewRequestsAsync(ids, ct).ConfigureAwait(false);
        var sites = (await ctx.Content.GetChangesetSitesAsync(ids, ct).ConfigureAwait(false)).ToLookup(s => s.Changeset, s => s.Site);
        var names = await ActorNames.LoadAsync(ctx, rows.Select(r => r.Owner.Id).Concat(authors.SelectMany(a => a).Select(a => a.Id)), ct).ConfigureAwait(false);
        var next = rows.Count == limit ? ListPosition.Format(Key(rows[^1]), rows[^1].Id)
            : awaiting && left <= 0 && lastLooked is not null ? ListPosition.Format(Key(lastLooked), lastLooked.Id)
            : null;
        return new ChangesetList([.. rows.Select(r => ChangesetViews.Summary(r, names) with
        {
            ReviewRequestedAt = requests.TryGetValue(r.Id, out var at) ? at : null,
            Authors = [.. authors[r.Id].Select(a => ChangesetAuthorView.From(a, names))],
            Sites = [.. sites[r.Id]],
        })], next);
    }
}

internal sealed class UpdateChangesetHandler : IOperationHandler<UpdateChangeset, ChangesetView>
{
    public async ValueTask<ChangesetView> Handle(UpdateChangeset op, OperationContext ctx, CancellationToken ct)
    {
        var row = await ChangesetRules.LockAsync(ctx, op.Changeset, exclusive: true, ct).ConfigureAwait(false);
        ChangesetRules.CheckVersion(row, op.Version);
        // What a changeset is called is part of what was scheduled, published or abandoned: it changes only while its content can.
        ChangesetRules.EnsureWritable(row);
        await ChangesetAccess.RequireRenameAsync(ctx, row, ct).ConfigureAwait(false);
        var title = op.Title?.Trim() ?? row.Title;
        var description = op.Description ?? row.Description;
        if (title == row.Title && description == row.Description)
        {
            return await ChangesetViews.BuildAsync(ctx, row, ct).ConfigureAwait(false);
        }
        var updated = ChangesetRules.Touch(ctx, row) with { Title = title, Description = description };
        await ctx.Content.UpdateChangesetAsync(updated, ct).ConfigureAwait(false);
        ChangesetRules.EmitTransition(ctx, EventTypes.ChangesetUpdated, updated);
        return await ChangesetViews.BuildAsync(ctx, updated, ct).ConfigureAwait(false);
    }
}

internal sealed class AddChangesetEntryHandler : IOperationHandler<AddChangesetEntry, ChangesetView>
{
    public async ValueTask<ChangesetView> Handle(AddChangesetEntry op, OperationContext ctx, CancellationToken ct)
    {
        var changeset = await ChangesetRules.LockAsync(ctx, op.Changeset, exclusive: false, ct).ConfigureAwait(false);
        ChangesetRules.EnsureWritable(changeset);
        changeset = await ChangesetRules.ForWriteAsync(ctx, changeset, ct).ConfigureAwait(false);
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: true, ct, layer: changeset.Id).ConfigureAwait(false);
        var requested = ChangesetViews.ResolveParts(ctx, loaded, op.Parts, p => p.Published is not null || p.SharedDraft is not null || p.Draft is not null);
        var changes = await ctx.Content.GetChangesAsync(changeset.Id, ct).ConfigureAwait(false);
        // Move: from the shared draft, which is checkpointed (its work stays in the history) and then discarded.
        var move = op.Move == true;
        var from = move ? Forking.FromShared : op.From;
        var discard = move || op.DiscardShared == true;

        string ForkSource(PartState part) => from ?? (part.Published is not null ? Forking.FromPublished : Forking.FromShared);

        // Rule 1: when one language's shared draft enters, every language with a shared draft enters together,
        // whatever 'parts' named. Their shared drafts are already alike, so nothing is aligned afterwards.
        var parts = requested.ToList();
        var asked = requested.Where(p => p.Draft is null && ForkSource(p) == Forking.FromShared && MatchedWrites.HasSharedDraft(p) && !p.IsInvariant)
            .Select(p => p.Locale).ToList();
        List<string> companions = [];
        if (asked.Count > 0 && !ctx.MatchedCarryDisabled)
        {
            var present = parts.Select(p => p.Locale).ToHashSet(StringComparer.Ordinal);
            companions = [.. MatchedWrites.ComingAlong(loaded, changes, asked).Where(l => !present.Contains(l))];
            foreach (var locale in companions)
            {
                parts.Add(loaded.Variant(locale)!);
            }
        }

        CheckBaseRevision(op, requested);

        // The rights and edit leases of every language that enters are checked before anything is written.
        if (loaded.Type.HasMatchedList && loaded.Type.HasVariants)
        {
            var forkedLocales = parts.Where(p => p.Draft is null && !p.IsInvariant).Select(p => p.Locale).ToList();
            await MatchedWrites.RequireEnteringAsync(ctx, loaded, changeset.Id, forkedLocales, sharedLayer: discard, ct).ConfigureAwait(false);
        }
        if (companions.Count > 0)
        {
            MatchedWrites.WarnEntering(ctx, companions, asked);
        }

        var existing = loaded.Variants.Values.Where(p => p.Draft is not null).Select(p => p.Locale).Order(StringComparer.Ordinal).ToList();
        // The shared drafts thrown away take a revision of their own, before the changeset's: a revision belongs to one layer,
        // and an entry's events are in the order of their revisions (IEventStore.IsRevisionOfAnotherLayerAsync).
        long? discarded = discard && parts.Any(p => p.Draft is null && p.SharedDraft is not null)
            ? await ctx.Content.NextRevisionAsync(loaded.Entry.Id, ct).ConfigureAwait(false)
            : null;
        long? revision = null;
        var forked = new List<string?>();
        var entering = new List<string>();
        foreach (var part in parts)
        {
            Forking.EnsureNotTakenDown(part, changes);
            if (part.Draft is not null)
            {
                continue;
            }
            revision ??= await ctx.Content.NextRevisionAsync(loaded.Entry.Id, ct).ConfigureAwait(false);
            var source = companions.Contains(part.Locale, StringComparer.Ordinal) ? Forking.FromShared : ForkSource(part);
            var state = Forking.Fork(ctx, part, source, revision.Value, out _);
            await Forking.WriteForkAsync(ctx, state, ct).ConfigureAwait(false);
            loaded = loaded.WithPart(state);
            forked.Add(part.IsInvariant ? null : part.Locale);
            if (!part.IsInvariant)
            {
                entering.Add(part.Locale);
            }

            if (discard && part.SharedDraft is { } shared)
            {
                if (move && shared.ChangedFields.Count > 0)
                {
                    await Checkpoints.WriteAsync(ctx, part with { Layer = null, Draft = shared, SharedInChangeset = null }, CheckpointReasons.Discard,
                        $"Moved into the changeset {changeset.Id}", loaded.SharedParent, ctx.Actor.ToRef(), ctx.Now, ct).ConfigureAwait(false);
                }
                await DraftDiscards.DiscardSharedAsync(ctx, part, shared, discarded!.Value, ct).ConfigureAwait(false);
            }
        }

        if (entering.Count > 0)
        {
            // Rule 3: carry the drafts already in the changeset into the entering ones, then the entering ones'
            // difference into the other drafts and live languages without one.
            var alignedRevision = revision ?? await ctx.Content.NextRevisionAsync(loaded.Entry.Id, ct).ConfigureAwait(false);
            loaded = (await MatchedWrites.ReconcileEnteringAsync(ctx, new ResolvedTarget(changeset), loaded, entering,
                existing.Where(l => !entering.Contains(l, StringComparer.Ordinal)).ToList(), alignedRevision,
                loaded.CurrentParent, ct).ConfigureAwait(false)).Loaded;
        }

        if (forked.Count > 0)
        {
            var entryChanges = await ctx.Content.GetEntryChangesAsync(loaded.Entry.Id, ct).ConfigureAwait(false);
            await DraftProjection.ProjectLayerAsync(ctx, loaded, entryChanges, ct).ConfigureAwait(false);
            if (discard)
            {
                await DraftProjection.RefreshAsync(ctx, loaded.Entry.Id, ct).ConfigureAwait(false);
            }
            ctx.Emit(EventTypes.ChangesetEntryAdded, loaded.Entry.Id, changeset.Id, new ChangesetEntryPayload(loaded.Entry.Id, forked, from) { Revision = revision },
                AroniaJson.Context.ChangesetEntryPayload);
        }
        return await ChangesetViews.BuildAsync(ctx, changeset, ct).ConfigureAwait(false);
    }

    /// <summary>Refuses a shared draft that isn't the one the caller read. Parts the changeset has already aren't taken from it.</summary>
    private static void CheckBaseRevision(AddChangesetEntry op, IReadOnlyCollection<PartState> parts)
    {
        var taken = parts.Where(p => p.Draft is null).ToList();
        if (op.BaseRevision is not { } read || taken.Count == 0)
        {
            return;
        }
        long? now = taken.Max(p => p.SharedDraft?.Revision);
        if (now != read)
        {
            throw Fail.Conflict(ConflictReason.RevisionMismatch,
                now is null
                    ? $"The entry '{op.Entry.Id}' has no shared draft any more; it was read at revision {read}."
                    : $"The shared draft of '{op.Entry.Id}' is at revision {now}, not {read}.",
                "Read the entry's drafts again (drafts.list), and send the newest revision of the shared draft's parts as baseRevision if they should still go into the changeset.",
                fix: new ProblemFix("drafts.list", new JsonObject { ["entry"] = op.Entry.Id.ToString() }));
        }
    }
}

internal sealed class RemoveChangesetEntryHandler : IOperationHandler<RemoveChangesetEntry, ChangesetView>
{
    public async ValueTask<ChangesetView> Handle(RemoveChangesetEntry op, OperationContext ctx, CancellationToken ct)
    {
        if (op.Move == true)
        {
            return await ViewAsync(ctx, await MoveOut.RunAsync(ctx, op, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        }
        var changeset = await ChangesetRules.LockAsync(ctx, op.Changeset, exclusive: false, ct).ConfigureAwait(false);
        ChangesetRules.EnsureWritable(changeset);
        changeset = await ChangesetRules.ForWriteAsync(ctx, changeset, ct).ConfigureAwait(false);
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: true, ct, includeDeleted: true, layer: changeset.Id).ConfigureAwait(false);
        var entryId = loaded.Entry.Id;

        if (loaded.Entry.CreatedIn == changeset.Id && (op.Parts is null || op.Parts.Contains("invariant")))
        {
            // An entry created in the changeset exists nowhere else: removing it removes the entry.
            var referrers = await ctx.Content.GetChangesetReferencesToAsync(changeset.Id, entryId, ct).ConfigureAwait(false);
            if (referrers.Count > 0)
            {
                throw Fail.Validation(ValidationReason.Referenced, "The entry is still referenced in the changeset",
                    $"Other drafts in the changeset refer to '{entryId}': {string.Join(", ", referrers.Select(r => $"'{r.FieldPath}' of '{r.FromEntryId}'").Distinct())}.",
                    "Change those references first.",
                    [.. referrers.Select(r => (r.FromEntryId, r.FieldPath)).Distinct().Select((r, i) => new ProblemError($"/referrers/{i}", "referenced",
                        $"'{r.FieldPath}' of entry '{r.FromEntryId}' refers to it"))]);
            }
            // Pages under it in the changeset (created there, or moved there by sync's own step) would be left under
            // nothing. Refused, as references are, rather than removed along with it (#204); any other move under it is
            // refused already. A create or a recorded move under it takes the placement lock under it in the changeset
            // first, so taking it here (after the entry's lock, before reading: ADR 0022) keeps one from landing between
            // the check and the purge.
            if (loaded.Type.IsTreePage && loaded.Entry.SiteId is { } siteId)
            {
                await MoveEntryHandler.LockPlacementAsync(ctx, siteId, changeset.Id, entryId, ct).ConfigureAwait(false);
            }
            var children = await DraftedChildrenAsync(ctx, await MovesAsync(ctx, changeset.Id, ct).ConfigureAwait(false), changeset.Id, entryId, ct).ConfigureAwait(false);
            if (children.Count > 0)
            {
                throw Fail.Validation(ValidationReason.DraftedChildren, "Pages are drafted under the entry",
                    $"{children.Count} page(s) sit under '{entryId}' in the changeset ({string.Join(", ", children)}).",
                    "Remove those pages from the changeset first (changesets.removeEntry), or move them under another page.",
                    [.. children.Select((c, i) => new ProblemError($"/children/{i}", "draftedChildren", $"Entry '{c}' is drafted under it"))],
                    extensions: new JsonObject { ["children"] = new JsonArray([.. children.Select(c => (JsonNode)c.ToString())]) });
            }
            await DraftDiscards.PurgeCreatedAsync(ctx, entryId, changeset.Id, ct).ConfigureAwait(false);
            await DraftProjection.SyncDroppedAsync(ctx, loaded, ct).ConfigureAwait(false);
            await DiscardPendingBaseAsync(ctx, changeset, entryId, ct).ConfigureAwait(false);
            if (!ctx.SuppressChangesetEntryRemoved)
            {
                ctx.Emit(EventTypes.ChangesetEntryRemoved, entryId, changeset.Id, new ChangesetEntryPayload(entryId, [null], null), AroniaJson.Context.ChangesetEntryPayload);
            }
            return await ViewAsync(ctx, changeset, ct).ConfigureAwait(false);
        }

        var parts = ChangesetViews.ResolveParts(ctx, loaded, op.Parts, p => p.Draft is not null).Where(p => p.Draft is not null).ToList();
        foreach (var part in parts)
        {
            await DraftDiscards.DiscardInChangesetAsync(ctx, entryId, part.Locale, changeset.Id, ct).ConfigureAwait(false);
        }
        if (op.Parts is null)
        {
            // Its structural changes go too (a move, an unpublish): the entry where the changeset has it (ADR 0033).
            await EntryLimits.RequireAsync(ctx, loaded, EntryLimits.All(loaded), ct).ConfigureAwait(false);
            await ctx.Content.DeleteChangesAsync(changeset.Id, entryId, null, ct).ConfigureAwait(false);
            await DiscardPendingBaseAsync(ctx, changeset, entryId, ct).ConfigureAwait(false);
        }
        await DraftProjection.RefreshAsync(ctx, entryId, ct).ConfigureAwait(false);
        if (!ctx.SuppressChangesetEntryRemoved)
        {
            ctx.Emit(EventTypes.ChangesetEntryRemoved, entryId, changeset.Id,
                new ChangesetEntryPayload(entryId, [.. parts.Select(p => p.IsInvariant ? null : p.Locale)], null), AroniaJson.Context.ChangesetEntryPayload);
        }
        return await ViewAsync(ctx, changeset, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes a closed set of entries from a changeset in one go: entries created in it are purged, others lose
    /// their drafts and recorded changes. References among the set don't refuse it, since every referrer in the
    /// set goes too. Callers take the changeset lock (and placement locks for created pages) before any write.
    /// </summary>
    internal static async ValueTask RemoveManyAsync(OperationContext ctx, ChangesetRow changeset, IReadOnlyCollection<Guid> entries, bool notify, CancellationToken ct)
    {
        var ordered = entries.Distinct().Order().ToList();
        if (ordered.Count == 0)
        {
            return;
        }
        await ctx.Content.LockEntriesAsync(ordered, ct).ConfigureAwait(false);
        foreach (var entryId in ordered)
        {
            var loaded = await EntryLoader.LoadAsync(ctx, new EntryRef(entryId), lockEntry: false, ct, includeDeleted: true, layer: changeset.Id).ConfigureAwait(false);
            if (loaded.Entry.CreatedIn == changeset.Id)
            {
                await DraftDiscards.PurgeCreatedAsync(ctx, entryId, changeset.Id, ct).ConfigureAwait(false);
                await DraftProjection.SyncDroppedAsync(ctx, loaded, ct).ConfigureAwait(false);
                await DiscardPendingBaseAsync(ctx, changeset, entryId, ct).ConfigureAwait(false);
                if (notify && !ctx.SuppressChangesetEntryRemoved)
                {
                    ctx.Emit(EventTypes.ChangesetEntryRemoved, entryId, changeset.Id, new ChangesetEntryPayload(entryId, [null], null), AroniaJson.Context.ChangesetEntryPayload);
                }
                continue;
            }
            var parts = loaded.AllParts.Where(p => p.Draft is not null).ToList();
            foreach (var part in parts)
            {
                await DraftDiscards.DiscardInChangesetAsync(ctx, entryId, part.Locale, changeset.Id, ct).ConfigureAwait(false);
            }
            await EntryLimits.RequireAsync(ctx, loaded, EntryLimits.All(loaded), ct).ConfigureAwait(false);
            await ctx.Content.DeleteChangesAsync(changeset.Id, entryId, null, ct).ConfigureAwait(false);
            await DiscardPendingBaseAsync(ctx, changeset, entryId, ct).ConfigureAwait(false);
            await DraftProjection.RefreshAsync(ctx, entryId, ct).ConfigureAwait(false);
            if (notify && !ctx.SuppressChangesetEntryRemoved)
            {
                ctx.Emit(EventTypes.ChangesetEntryRemoved, entryId, changeset.Id,
                    new ChangesetEntryPayload(entryId, [.. parts.Select(p => p.IsInvariant ? null : p.Locale)], null), AroniaJson.Context.ChangesetEntryPayload);
            }
        }
    }

    /// <summary>What sync wrote of an entry goes when the whole entry leaves its changeset.</summary>
    private static async ValueTask DiscardPendingBaseAsync(OperationContext ctx, ChangesetRow changeset, Guid entryId, CancellationToken ct)
    {
        if (changeset.Kind == ChangesetKinds.Sync)
        {
            await Aronia.Sync.SyncApplier.DiscardPendingAsync(ctx, changeset.Id, ct, entryId).ConfigureAwait(false);
        }
    }

    /// <summary>The changeset as the removal left it, all of it read again: not for a sync, which removes many entries as steps and reads none of the views.</summary>
    private static async ValueTask<ChangesetView> ViewAsync(OperationContext ctx, ChangesetRow changeset, CancellationToken ct) =>
        ctx.InStep ? null! : await ChangesetViews.BuildAsync(ctx, changeset, ct).ConfigureAwait(false);

    /// <summary>The parent each page the changeset moves goes under there (null: the site's top).</summary>
    internal static async ValueTask<IReadOnlyDictionary<Guid, Guid?>> MovesAsync(OperationContext ctx, Guid changesetId, CancellationToken ct) =>
        (await ctx.Content.GetChangesAsync(changesetId, ct).ConfigureAwait(false))
            .Where(c => c.Kind == ChangeKinds.Move)
            .ToDictionary(c => c.EntryId, c => Guid.TryParse((string?)c.Payload["parent"], out var p) ? p : (Guid?)null);

    /// <summary>
    /// The pages the changeset has under the entry: those its drafts (or drafted places) name as their parent, unless the
    /// changeset moves them elsewhere (<paramref name="moves"/>, from <see cref="MovesAsync"/>), and those it moves there. A
    /// draft keeps the parent it was written under; a move in the changeset is a change of its own, which wins (EntryLoader).
    /// </summary>
    internal static async ValueTask<IReadOnlyList<Guid>> DraftedChildrenAsync(OperationContext ctx, IReadOnlyDictionary<Guid, Guid?> moves, Guid changesetId, Guid entryId,
        CancellationToken ct)
    {
        var drafted = await ctx.Content.GetDraftsUnderAsync(changesetId, entryId, ct).ConfigureAwait(false);
        return [.. drafted.Where(c => !moves.TryGetValue(c, out var parent) || parent == entryId)
            .Concat(moves.Where(m => m.Value == entryId && m.Key != entryId).Select(m => m.Key))
            .Distinct().Order()];
    }
}

/// <summary>
/// An internal step of sync: removes a closed set of entries from a changeset together, under
/// <c>changesets.removeEntry</c>'s descriptor and policy.
/// </summary>
internal sealed record RemoveChangesetEntries : IOperation<ChangesetView>
{
    public required Guid Changeset { get; init; }

    public required IReadOnlyList<Guid> Entries { get; init; }
}

internal sealed class RemoveChangesetEntriesHandler : IOperationHandler<RemoveChangesetEntries, ChangesetView>
{
    public async ValueTask<ChangesetView> Handle(RemoveChangesetEntries op, OperationContext ctx, CancellationToken ct)
    {
        var changeset = await ChangesetRules.LockAsync(ctx, op.Changeset, exclusive: false, ct).ConfigureAwait(false);
        ChangesetRules.EnsureWritable(changeset);
        changeset = await ChangesetRules.ForWriteAsync(ctx, changeset, ct).ConfigureAwait(false);
        await RemoveChangesetEntryHandler.RemoveManyAsync(ctx, changeset, op.Entries, notify: true, ct).ConfigureAwait(false);
        return null!;
    }
}

internal sealed class DiffChangesetHandler : IOperationHandler<DiffChangeset, ChangesetDiff>
{
    public async ValueTask<ChangesetDiff> Handle(DiffChangeset op, OperationContext ctx, CancellationToken ct)
    {
        var changeset = await ChangesetRules.GetAsync(ctx, op.Changeset, ct).ConfigureAwait(false);
        var after = op.Cursor is { Length: > 0 } cursor ? DiffCursor.Decode(cursor, changeset.Id) : (Guid?)null;
        var limit = op.Limit ?? 50;
        var entries = new List<ChangesetEntryDiff>();
        var total = 0;
        string? next = null;
        ReviewSeen? seen = null;
        if (ChangesetStates.Writable.Contains(changeset.State) || changeset.State is ChangesetStates.Scheduled or ChangesetStates.Failed)
        {
            // One page of entries (and one more id, to know whether a next page exists): only their plans are loaded.
            var (ids, count) = await ctx.Content.ListChangesetEntriesAsync(changeset.Id, after, limit + 1, ct).ConfigureAwait(false);
            total = count;
            var page = ids.Take(limit).ToList();
            seen = await ReviewSeen.LastAsync(ctx, changeset.Id, page, ct).ConfigureAwait(false);
            next = ids.Count > limit ? DiffCursor.Encode(changeset.Id, page[^1]) : null;
            var plans = (await ChangesetPublishing.LoadPlansAsync(ctx, changeset, null, lockEntries: false, ct, page).ConfigureAwait(false))
                .ToDictionary(p => p.Before.Entry.Id);
            foreach (var id in page)
            {
                var plan = plans[id];
                var loaded = plan.Before;
                if (!ctx.Actor.ReadsSite(loaded.Entry.SiteId))
                {
                    // An entry of a site a grant's site limit leaves out: named, its type and changes not shown
                    // (docs/spec/09-security.md#grant-limits-m21; M21-B's verification).
                    entries.Add(new ChangesetEntryDiff(loaded.Entry.Id, loaded.Type.Key, null, plan.Create, [], []) { Unreadable = true });
                    continue;
                }
                var parts = loaded.AllParts.Where(p => p.Draft is not null).Select(p =>
                {
                    var (fields, before, after) = p.DraftedChanges();
                    var changes = FieldChanges.Between(p.Schema, p.Published is null ? null : before, after, fields);
                    return new ChangesetPartDiff(p.IsInvariant ? null : p.Locale, changes, (JsonArray)p.Draft!.Conflicts.DeepClone());
                }).ToList();
                var locale = Entries.FindEntriesHandler.SummaryLocale(ctx, loaded);
                // What publishing does to who reads its pages, against what readers have now (not when it was recorded): a
                // visibility change, and a move of a published page under another parent, with the pages whose effective
                // visibility they change (as the setVisibility and move dry runs count them). A widening shows as one.
                var placed = loaded.Moved ? await ctx.Content.GetPlacementAsync(loaded.Entry.Id, ct).ConfigureAwait(false) : null;
                var moves = placed is not null && placed.ParentId != loaded.CurrentParent;
                var changesOwn = loaded.VisibilityChange is { } changed && changed != loaded.Entry.Visibility;
                var visibility = changesOwn || moves
                    ? await Visibilities.AffectedAsync(ctx, loaded, loaded.Entry.Visibility, moves ? placed!.ParentId : loaded.CurrentParent,
                        Content.VisibilityRule.Parse(loaded.Visibility), loaded.CurrentParent, ct).ConfigureAwait(false)
                    : null;
                if (visibility is { Count: 0 } && !changesOwn)
                {
                    visibility = null; // a move that changes nobody's reading
                }
                var untilChanges = plan.Changes.Where(c => c.Kind == ChangeKinds.PublishUntil).Select(c =>
                {
                    var key = c.Locale ?? PartRow.Invariant;
                    var before = loaded.AllParts.FirstOrDefault(p => p.Locale == key)?.Part.PublishUntil;
                    return new PublishUntilPartChange(c.Locale, before, EntryLoader.ParsePublishUntil(c.Payload));
                }).ToList();
                entries.Add(new ChangesetEntryDiff(loaded.Entry.Id, loaded.Type.Key, loaded.TitleIn(locale), plan.Create, parts,
                    [.. plan.Changes.Where(c => c.Kind != ChangeKinds.Create).Select(c => new ChangesetChange(c.Kind, c.Locale))])
                {
                    Visibility = visibility,
                    Since = seen?.Since(ctx, loaded),
                    PublishUntil = untilChanges.Count == 0 ? null : new PublishUntilDiff(untilChanges),
                });
            }
        }
        var content = changeset.State is ChangesetStates.Published or ChangesetStates.Abandoned && changeset.ContentHash is { } stored
            ? new ChangesetRules.ChangesetContent(stored, new Dictionary<Guid, string>())
            : await ChangesetRules.ContentAsync(ctx, changeset.Id, null, null, null, ct).ConfigureAwait(false);
        var hash = content.Hash;
        var review = await ChangesetReviews.ViewAsync(ctx, changeset, hash, ct).ConfigureAwait(false);
        return new ChangesetDiff(changeset.Id, hash, seen is null ? entries : [.. entries.Select(e => e with { Since = seen.Around(e.Entry, e.Since, content) })])
        {
            Total = total,
            Since = seen is null ? null : await seen.ViewAsync(ctx, content, first: after is null, ct).ConfigureAwait(false),
            Next = next,
            State = ChangesetReviews.ShownState(changeset.State, review),
            Review = review,
        };
    }
}

internal sealed class ValidateChangesetHandler : IOperationHandler<ValidateChangeset, ChangesetValidation>
{
    public async ValueTask<ChangesetValidation> Handle(ValidateChangeset op, OperationContext ctx, CancellationToken ct)
    {
        var changeset = await ChangesetRules.GetAsync(ctx, op.Changeset, ct).ConfigureAwait(false);
        var hash = await ChangesetRules.ContentHashAsync(ctx, changeset.Id, ct).ConfigureAwait(false);
        var collected = new List<ChangesetProblem>();
        List<EntryOutcome>? outcomes = null;
        try
        {
            outcomes = await ChangesetPublishing.ValidateNowAsync(ctx, changeset, lockEntries: false, ct, problems: collected).ConfigureAwait(false);
        }
        catch (ProblemException ex) when (!Fail.IsBusy(ex))
        {
            collected.Add(new ChangesetProblem(ex.Entry, ex.Problem));
        }
        if (outcomes is not null)
        {
            // Warnings only for this changeset's entries, never for another scheduled changeset checked alongside.
            MatchedWrites.WarnSkipped(ctx, outcomes);
        }
        if (collected.Count == 0)
        {
            return new ChangesetValidation(true, null, hash);
        }
        return new ChangesetValidation(false, collected[0].Problem, hash)
        {
            Problems = [.. collected.Take(100)],
            ProblemCount = collected.Count,
        };
    }
}

internal sealed class PublishChangesetHandler : IOperationHandler<PublishChangeset, ChangesetPublishResult>
{
    public async ValueTask<ChangesetPublishResult> Handle(PublishChangeset op, OperationContext ctx, CancellationToken ct)
    {
        // ADR 0019: the publish lock first, then the changeset row, then the entries in id order.
        await ctx.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
        var changeset = await ChangesetRules.LockAsync(ctx, op.Changeset, exclusive: true, ct).ConfigureAwait(false);
        ChangesetRules.CheckVersion(changeset, op.Version);
        if (!ChangesetStates.Writable.Contains(changeset.State))
        {
            throw ChangesetRules.NotOpen(changeset, changeset.State == ChangesetStates.Scheduled
                ? "It publishes when due. To publish it now, unschedule it first."
                : "Only an open changeset can be published.");
        }
        return await ChangesetPublishing.PublishAsync(ctx, changeset, op.ContentHash, ct).ConfigureAwait(false);
    }
}

internal sealed class ScheduleChangesetHandler : IOperationHandler<ScheduleChangeset, ChangesetScheduleResult>
{
    public async ValueTask<ChangesetScheduleResult> Handle(ScheduleChangeset op, OperationContext ctx, CancellationToken ct)
    {
        await ctx.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
        var changeset = await ChangesetRules.LockAsync(ctx, op.Changeset, exclusive: true, ct).ConfigureAwait(false);
        ChangesetRules.CheckVersion(changeset, op.Version);
        if (!ChangesetStates.Writable.Contains(changeset.State))
        {
            throw ChangesetRules.NotOpen(changeset, changeset.State == ChangesetStates.Scheduled
                ? "Unschedule it first to schedule it for another time."
                : "Only an open changeset can be scheduled.");
        }
        var publishAt = op.PublishAt.ToUniversalTime();
        publishAt = publishAt.AddTicks(-(publishAt.Ticks % 10));
        if (publishAt <= ctx.Now)
        {
            throw Fail.Usage(UsageReason.BadInput, "'publishAt' must be in the future.", "Publish it now with changesets.publish instead.",
                [new ProblemError("/publishAt", "badInput", "Not in the future")]);
        }
        var hash = await ChangesetScheduling.ValidateScheduleAsync(ctx, changeset, publishAt, op.ContentHash, ct).ConfigureAwait(false);
        return await ChangesetScheduling.ApplyScheduleAsync(ctx, changeset, publishAt, hash, ct).ConfigureAwait(false);
    }
}

internal sealed class UnscheduleChangesetHandler : IOperationHandler<UnscheduleChangeset, ChangesetView>
{
    public async ValueTask<ChangesetView> Handle(UnscheduleChangeset op, OperationContext ctx, CancellationToken ct)
    {
        await ctx.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
        var changeset = await ChangesetRules.LockAsync(ctx, op.Changeset, exclusive: true, ct).ConfigureAwait(false);
        ChangesetRules.CheckVersion(changeset, op.Version);
        if (changeset.State is not (ChangesetStates.Scheduled or ChangesetStates.Failed))
        {
            throw ChangesetRules.NotOpen(changeset, "Only a scheduled or failed changeset can be unscheduled.");
        }
        var open = await ChangesetScheduling.UnscheduleAsync(ctx, changeset, ct).ConfigureAwait(false);
        return await ChangesetViews.BuildAsync(ctx, open, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// What abandoning a changeset does, shared by <see cref="AbandonChangesetHandler"/> and the plan runs that replace a
/// failed or cancelled run's changeset (<see cref="Aronia.Plans.FailedRunChangesets"/>).
/// </summary>
internal static class ChangesetAbandoning
{
    /// <summary>A changeset locked for abandoning, with the entries in it and those it created.</summary>
    internal sealed record Gathered(ChangesetRow Changeset, IReadOnlyList<Guid> Entries, HashSet<Guid> Created);

    /// <summary>
    /// Reads what abandoning the changeset removes: every entry that exists only in it, whether or not a create change
    /// still names it (none may be left behind pointing at an abandoned changeset, where nothing can reach it and a
    /// plan's upsert by the same id would find it in the way), and which of them were created in it.
    /// </summary>
    public static async ValueTask<Gathered> GatherAsync(OperationContext ctx, ChangesetRow changeset, CancellationToken ct)
    {
        var changes = await ctx.Content.GetChangesAsync(changeset.Id, ct).ConfigureAwait(false);
        var drafts = await ctx.Content.GetChangesetDraftsAsync(changeset.Id, ct).ConfigureAwait(false);
        var createdIn = await ctx.Content.GetEntriesCreatedInAsync(changeset.Id, ct).ConfigureAwait(false);
        var entries = drafts.Select(d => d.EntryId).Concat(changes.Select(c => c.EntryId)).Concat(createdIn).Distinct().Order().ToList();
        var created = changes.Where(c => c.Kind == ChangeKinds.Create).Select(c => c.EntryId).Concat(createdIn).ToHashSet();
        return new Gathered(changeset, entries, created);
    }

    /// <summary>Abandoning drops everyone's work in it: grant limits must cover every entry where the changeset has it (ADR 0033).</summary>
    public static async ValueTask RequireLimitsAsync(OperationContext ctx, Gathered gathered, CancellationToken ct)
    {
        if (EntryLimits.Unlimited(ctx))
        {
            return;
        }
        var places = new List<Access.EntryPlace>();
        foreach (var id in gathered.Entries)
        {
            var loaded = await EntryLoader.LoadAsync(ctx, new EntryRef(id), lockEntry: false, ct, includeDeleted: true, layer: gathered.Changeset.Id).ConfigureAwait(false);
            places.Add(await EntryLimits.PlaceAsync(ctx, loaded, EntryLimits.All(loaded), ct).ConfigureAwait(false));
        }
        EntryLimits.Decide(ctx, places);
    }

    /// <summary>
    /// Removes the changeset's content and the entries created in it, then marks it abandoned with <paramref name="hash"/>.
    /// Its entries are already locked (the caller locks them with any others it holds, before its first write).
    /// </summary>
    public static async ValueTask<ChangesetRow> RemoveAsync(OperationContext ctx, Gathered gathered, string hash, CancellationToken ct)
    {
        var changeset = gathered.Changeset;
        // A publish may be deriving routes into the layer: it goes first, or finds the layer gone (ADR 0022, #195).
        await ctx.Content.LockDraftRoutesAsync(changeset.Id, ct).ConfigureAwait(false);
        // Who sees it afterwards goes by the sites it had.
        await ctx.Content.RecordClosedSitesAsync(changeset.Id, ct).ConfigureAwait(false);
        await ctx.Content.DeleteChangesetContentAsync(changeset.Id, ct).ConfigureAwait(false);
        foreach (var id in gathered.Entries)
        {
            if (gathered.Created.Contains(id))
            {
                await ctx.Content.PurgeUnpublishedEntryAsync(id, changeset.Id, ct).ConfigureAwait(false);
            }
            else
            {
                await ctx.Content.DeleteChangesAsync(changeset.Id, id, null, ct).ConfigureAwait(false);
            }
        }
        var abandoned = ChangesetRules.Touch(ctx, changeset) with
        {
            State = ChangesetStates.Abandoned,
            PublishAt = null,
            ContentHash = hash,
        };
        await ctx.Content.UpdateChangesetAsync(abandoned, ct).ConfigureAwait(false);
        ChangesetRules.EmitTransition(ctx, EventTypes.ChangesetAbandoned, abandoned);
        if (abandoned.Kind == ChangesetKinds.Sync)
        {
            await Aronia.Sync.SyncApplier.DiscardPendingAsync(ctx, abandoned.Id, ct).ConfigureAwait(false);
        }
        await Comments.CommentRules.AbandonedAsync(ctx, abandoned.Id, ct).ConfigureAwait(false);
        return abandoned;
    }
}

internal sealed class AbandonChangesetHandler : IOperationHandler<AbandonChangeset, ChangesetView>
{
    public async ValueTask<ChangesetView> Handle(AbandonChangeset op, OperationContext ctx, CancellationToken ct)
    {
        var changeset = await ChangesetRules.LockAsync(ctx, op.Changeset, exclusive: true, ct).ConfigureAwait(false);
        ChangesetRules.CheckVersion(changeset, op.Version);
        if (!ChangesetStates.Writable.Contains(changeset.State) && changeset.State != ChangesetStates.Failed)
        {
            throw ChangesetRules.NotOpen(changeset, changeset.State == ChangesetStates.Scheduled
                ? "Unschedule it first (changesets.unschedule)."
                : "Only an open or failed changeset can be abandoned.");
        }

        var gathered = await ChangesetAbandoning.GatherAsync(ctx, changeset, ct).ConfigureAwait(false);
        await ctx.Content.LockEntriesAsync(gathered.Entries, ct).ConfigureAwait(false);
        await ChangesetAbandoning.RequireLimitsAsync(ctx, gathered, ct).ConfigureAwait(false);
        var hash = await ChangesetRules.ContentHashAsync(ctx, changeset.Id, ct).ConfigureAwait(false);
        // Nothing abandoned can be restored (no checkpoint is written, and the entries created in it are purged): everyone
        // confirms with the dry run's token, bound to the content the dry run showed, so an edit since makes it stale.
        ctx.Observe($"changeset-content:{changeset.Id}", $"{hash}:{string.Join(',', gathered.Entries)}");
        ctx.RequireConfirmation(NeedsConfirmationReason.ConfirmTokenRequired, "Abandoning a changeset needs confirming",
            $"Abandoning changeset '{changeset.Title}' discards its drafts and removes the entries created in it, and can't be undone.");
        var abandoned = await ChangesetAbandoning.RemoveAsync(ctx, gathered, hash, ct).ConfigureAwait(false);
        return await ChangesetViews.BuildAsync(ctx, abandoned, ct).ConfigureAwait(false);
    }
}
