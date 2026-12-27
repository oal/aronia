using Aronia.Content;
using Aronia.Events;
using Aronia.Json;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// Taking parts out of published state, shared by unpublish and delete, through the publishing pipeline. The content
/// stays: an unpublished part keeps its values as a shared draft, so nothing is lost and publishing again brings it
/// back. With a changeset, the change is recorded in it instead, and applied when the changeset publishes.
/// </summary>
internal static class Unpublishing
{
    public static async ValueTask<EntryPublication> RunAsync(OperationContext ctx, EntryPlan plan, CancellationToken ct) =>
        (await Publisher.RunAsync(ctx, [plan], ct).ConfigureAwait(false))[0];

    public static EntryWriteResult Result(OperationContext ctx, EntryView view, bool unchanged, IReadOnlyList<WriteWarning>? warnings = null, WriteTarget? target = null) => new()
    {
        Entry = view,
        Target = target ?? WriteTarget.Shared,
        Draft = null,
        Changes = [],
        Warnings = warnings ?? [],
        Links = new WriteLinks(null, null, null),
        Undo = null,
        Unchanged = unchanged,
        DryRun = ctx.DryRun,
    };

    /// <summary>The parts an unpublish names: every published part, or the named variants that are published.</summary>
    public static List<PartState> ChooseParts(OperationContext ctx, LoadedEntry loaded, IReadOnlyList<string>? locales)
    {
        if (locales is null)
        {
            return [.. loaded.AllParts.Where(p => p.Published is not null)];
        }
        if (!loaded.Type.HasVariants)
        {
            throw Fail.Usage(UsageReason.BadInput, $"'{loaded.Type.Key}' has no localized fields, so it has no variants to unpublish.", "Leave out 'locales' to unpublish the entry.");
        }
        var parts = new List<PartState>();
        foreach (var locale in locales.Distinct(StringComparer.Ordinal))
        {
            EntryLoader.ResolveLocale(ctx, loaded.Entry, loaded.Type, locale);
            if (loaded.Variant(locale) is { Published: not null } variant)
            {
                parts.Add(variant);
            }
        }
        return parts;
    }
}

/// <summary>
/// Structural changes recorded in a changeset (<c>unpublish</c>, <c>delete</c>, <c>restore</c>): validated as part of
/// the changeset's future published state when it is scheduled or published. A changeset can't both draft a part and
/// take it down.
/// </summary>
internal static class ChangeRecording
{
    /// <summary>
    /// Whether a structural change goes into a changeset: one is named, or the policy sends the actor's writes to its
    /// per-client changeset (agents) and <c>target: "shared"</c> doesn't override it. A change made now instead is outside
    /// every changeset, so an actor confined to one is refused here (<see cref="ChangesetRules.EnsureWithin"/>), whatever
    /// the change turns out to do; a recorded one is asked about where its target is resolved.
    /// </summary>
    public static bool Recorded(OperationContext ctx, Guid? changeset, string? target)
    {
        if (changeset is not null || (target != "shared" && ctx.ChangesetPolicy.WritesToClientChangeset(ctx.Actor)))
        {
            return true;
        }
        ChangesetRules.EnsureWithin(ctx.Actor, null);
        return false;
    }

    public static async ValueTask<EntryWriteResult> RecordAsync(OperationContext ctx, Guid? changesetId, string? target, EntryRef reference, string kind, IReadOnlyList<string>? locales,
        CancellationToken ct)
    {
        var resolved = await WriteTargets.ResolveAsync(ctx, changesetId, target, ct, entry: reference.Id).ConfigureAwait(false);
        var changeset = resolved.Changeset ?? throw new InvalidOperationException("A structural change needs a changeset.");
        var loaded = await EntryLoader.LoadAsync(ctx, reference, lockEntry: false, ct, includeDeleted: kind == ChangeKinds.Restore, layer: changeset.Id).ConfigureAwait(false);
        // Grant limits: the entry where the changeset has it (ADR 0033).
        await EntryLimits.RequireAsync(ctx, loaded, locales is null ? EntryLimits.All(loaded) : [.. locales], ct).ConfigureAwait(false);
        var entryId = loaded.Entry.Id;
        if (loaded.Entry.CreatedIn == changeset.Id && kind != ChangeKinds.Restore)
        {
            throw Fail.Usage(UsageReason.BadInput, "The entry was created in this changeset, so there is nothing to take down.",
                "Remove it from the changeset instead (changesets.removeEntry).");
        }

        var rows = new List<ChangeRow>();
        WriteWarning? warning = null;
        switch (kind)
        {
            case ChangeKinds.Restore:
                if (loaded.Entry.Lifecycle == "active")
                {
                    throw Fail.Usage(UsageReason.BadInput, "The entry isn't deleted.", "Only a deleted entry can be restored.");
                }
                rows.Add(new ChangeRow(changeset.Id, entryId, null, kind, [], ctx.Now, ctx.Actor.ToRef()));
                break;
            case ChangeKinds.Delete:
                foreach (var part in loaded.AllParts.Where(p => p.Draft is not null))
                {
                    throw DraftedPart(part);
                }
                warning = await MoveEntryHandler.UnplacedChildrenWarningAsync(ctx, changeset.Id, loaded, ct).ConfigureAwait(false);
                // A delete takes every part down, so it replaces the entry's unpublishes.
                await ctx.Content.DeleteChangesAsync(changeset.Id, entryId, ChangeKinds.Unpublish, ct).ConfigureAwait(false);
                rows.Add(new ChangeRow(changeset.Id, entryId, null, kind, [], ctx.Now, ctx.Actor.ToRef()));
                break;
            default:
                if (locales is not null && !loaded.Type.HasVariants)
                {
                    throw Fail.Usage(UsageReason.BadInput, $"'{loaded.Type.Key}' has no localized fields, so it has no variants to unpublish.", "Leave out 'locales' to unpublish the entry.");
                }
                foreach (var locale in locales ?? [])
                {
                    EntryLoader.ResolveLocale(ctx, loaded.Entry, loaded.Type, locale);
                }
                var parts = locales is null ? loaded.AllParts.ToList() : [.. locales.Select(l => loaded.Variant(l)).OfType<PartState>()];
                foreach (var part in parts.Where(p => p.Draft is not null))
                {
                    throw DraftedPart(part);
                }
                if (locales is null)
                {
                    rows.Add(new ChangeRow(changeset.Id, entryId, null, kind, [], ctx.Now, ctx.Actor.ToRef()));
                }
                else
                {
                    rows.AddRange(locales.Distinct(StringComparer.Ordinal).Select(l => new ChangeRow(changeset.Id, entryId, l, kind, [], ctx.Now, ctx.Actor.ToRef())));
                }
                break;
        }
        foreach (var row in rows)
        {
            await ctx.Content.InsertChangeAsync(row, ct).ConfigureAwait(false);
            ctx.Emit(EventTypes.ChangesetChangeAdded, entryId, changeset.Id, new ChangesetChangePayload(entryId, row.Kind, row.Locale), AroniaJson.Context.ChangesetChangePayload);
        }
        var entryChanges = await ctx.Content.GetEntryChangesAsync(entryId, ct).ConfigureAwait(false);
        await DraftProjection.ProjectLayerAsync(ctx, loaded, entryChanges, ct).ConfigureAwait(false);

        var view = await EntryLoader.BuildViewAsync(ctx, loaded, EntryLoader.ResolveLocale(ctx, loaded.Entry, loaded.Type, locales?.FirstOrDefault()), ct).ConfigureAwait(false);
        // An agent confirms a recorded delete too: the token binds to where the dry run shows the page. A plan's binds as its publish does.
        if (kind == ChangeKinds.Delete && !ctx.InStep)
        {
            ctx.Observe($"gone:{entryId}", string.Join(";", view.Sys.Alternates.Select(a => $"{a.Key}:{a.Value}").Order(StringComparer.Ordinal)
                .Prepend($"{view.Sys.Parent}:{view.Sys.Url}")));
        }
        return Unpublishing.Result(ctx, view, unchanged: false, warning is null ? null : [warning], target: WriteTarget.For(changeset));
    }

    private static ProblemException DraftedPart(PartState part) =>
        Fail.Usage(UsageReason.BadInput,
            $"The changeset drafts {(part.IsInvariant ? "the entry's invariant part" : $"its '{part.Locale}' variant")}, so it can't also take it down.",
            "Remove those drafts from the changeset first (changesets.removeEntry with parts), or use another changeset.");
}

internal sealed class UnpublishEntryHandler : IOperationHandler<UnpublishEntry, EntryWriteResult>
{
    public async ValueTask<EntryWriteResult> Handle(UnpublishEntry op, OperationContext ctx, CancellationToken ct)
    {
        if (ChangeRecording.Recorded(ctx, op.Changeset, op.Target))
        {
            return await ChangeRecording.RecordAsync(ctx, op.Changeset, op.Target, op.Entry, ChangeKinds.Unpublish, op.Locales, ct).ConfigureAwait(false);
        }
        await ctx.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: true, ct).ConfigureAwait(false);
        var parts = Unpublishing.ChooseParts(ctx, loaded, op.Locales);

        var viewLocale = loaded.Type.HasVariants ? op.Locales?.FirstOrDefault() ?? EntryLoader.DefaultLocale(ctx.Schema, loaded.Entry.SiteId) : null;
        if (parts.Count == 0)
        {
            return Unpublishing.Result(ctx, await EntryLoader.BuildViewAsync(ctx, loaded, viewLocale, ct).ConfigureAwait(false), unchanged: true,
                [new WriteWarning("nothingToUnpublish", null, "Nothing chosen is published.")]);
        }

        var publication = await Unpublishing.RunAsync(ctx, new EntryPlan(loaded) { Unpublish = parts }, ct).ConfigureAwait(false);
        var after = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct).ConfigureAwait(false);
        return Unpublishing.Result(ctx, await EntryLoader.BuildViewAsync(ctx, after, viewLocale, ct).ConfigureAwait(false), unchanged: publication.Unpublished.Count == 0);
    }
}

internal sealed class DeleteEntryHandler : IOperationHandler<DeleteEntry, EntryWriteResult>
{
    public async ValueTask<EntryWriteResult> Handle(DeleteEntry op, OperationContext ctx, CancellationToken ct)
    {
        if (ChangeRecording.Recorded(ctx, op.Changeset, op.Target))
        {
            return await ChangeRecording.RecordAsync(ctx, op.Changeset, op.Target, op.Entry, ChangeKinds.Delete, null, ct).ConfigureAwait(false);
        }
        await ctx.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: true, ct).ConfigureAwait(false);
        var parts = loaded.AllParts.Where(p => p.Published is not null).ToList();
        var hidden = await MoveEntryHandler.UnplacedChildrenWarningAsync(ctx, null, loaded, ct).ConfigureAwait(false);

        // Deleting unpublishes every part (with the same validation) and marks the entry deleted. Nothing moves, so
        // restoring needs no bookkeeping.
        await Unpublishing.RunAsync(ctx, new EntryPlan(loaded) { Unpublish = parts, Lifecycle = "deleted" }, ct).ConfigureAwait(false);
        var after = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct, includeDeleted: true).ConfigureAwait(false);
        var locale = EntryLoader.ResolveLocale(ctx, loaded.Entry, loaded.Type, null);
        return Unpublishing.Result(ctx, await EntryLoader.BuildViewAsync(ctx, after, locale, ct).ConfigureAwait(false), unchanged: false, hidden is null ? null : [hidden]);
    }
}

internal sealed class RestoreEntryHandler : IOperationHandler<RestoreEntry, EntryWriteResult>
{
    public async ValueTask<EntryWriteResult> Handle(RestoreEntry op, OperationContext ctx, CancellationToken ct)
    {
        if (ChangeRecording.Recorded(ctx, op.Changeset, op.Target))
        {
            return await ChangeRecording.RecordAsync(ctx, op.Changeset, op.Target, op.Entry, ChangeKinds.Restore, null, ct).ConfigureAwait(false);
        }
        // Restoring changes what may be published (ADR 0019), so it takes the publish lock like unpublish and delete.
        await ctx.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: true, ct, includeDeleted: true).ConfigureAwait(false);
        var locale = EntryLoader.ResolveLocale(ctx, loaded.Entry, loaded.Type, null);
        if (loaded.Entry.Lifecycle == "active")
        {
            return Unpublishing.Result(ctx, await EntryLoader.BuildViewAsync(ctx, loaded, locale, ct).ConfigureAwait(false), unchanged: true,
                [new WriteWarning("notDeleted", null, "The entry isn't deleted.")]);
        }
        Changesets.ChangesetReviews.EnsureDirectAllowed(ctx, [loaded.Entry]);
        // Grant limits: the entry where the shared draft has it (ADR 0033).
        await EntryLimits.RequireAsync(ctx, loaded, EntryLimits.All(loaded), ct).ConfigureAwait(false);
        await Publisher.CheckRestoredKeyAsync(ctx, loaded, ct).ConfigureAwait(false);
        string? movedKey = null;
        if (loaded.Type.IsTreePage && loaded.Placement is null && loaded.Entry.SiteId is { } siteId && loaded.Created is { SortKey: { Length: > 0 } draftKey })
        {
            // Back at its draft key, unless a sibling took that key while it was deleted (a page created after the last
            // one gets the key the deleted last one had): then right after that sibling.
            await MoveEntryHandler.LockPlacementAsync(ctx, siteId, null, loaded.CurrentParent, ct).ConfigureAwait(false);
            var siblings = await MoveEntryHandler.SiblingsAsync(ctx, null, siteId, loaded.CurrentParent, loaded.Entry.Id, ct).ConfigureAwait(false);
            if (siblings.Any(s => s.SortKey == draftKey))
            {
                movedKey = FractionalIndex.Between(draftKey, siblings.FirstOrDefault(s => string.CompareOrdinal(s.SortKey, draftKey) > 0)?.SortKey);
            }
        }
        await ctx.Content.SetLifecycleAsync(loaded.Entry.Id, "active", ct).ConfigureAwait(false);
        if (movedKey is not null)
        {
            await ctx.Content.SetDraftPlaceAsync(loaded.Entry.Id, loaded.CurrentParent, movedKey, ct).ConfigureAwait(false);
        }
        ctx.RecordSharedStateChange(loaded.Entry.Id);
        await Publisher.RestoreKeyAsync(ctx, loaded, ct).ConfigureAwait(false);
        var restoreTags = loaded.Type.IsRedirect
            ? Routing.RedirectCacheTags(ctx.Schema, loaded.Entry.SiteId, loaded.Type, loaded.Invariant.Published?.Data ?? loaded.Invariant.LastPublished?.Data)
            : [];
        ctx.Emit(EventTypes.EntryRestored, loaded.Entry.Id, new EntryLifecyclePayload(loaded.Entry.Type, loaded.Entry.SiteId), AroniaJson.Context.EntryLifecyclePayload,
            restoreTags.Count > 0 ? restoreTags : null);
        var after = loaded with { Entry = loaded.Entry with { Lifecycle = "active" } };
        await DraftProjection.RefreshAsync(ctx, loaded.Entry.Id, ct).ConfigureAwait(false);
        return Unpublishing.Result(ctx, await EntryLoader.BuildViewAsync(ctx, after, locale, ct).ConfigureAwait(false), unchanged: false);
    }
}
