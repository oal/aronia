using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Events;
using Aronia.Json;
using Aronia.Operations.Access;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Changesets;

/// <summary>
/// <c>changesets.removeEntry</c> with <c>move</c> (docs/spec/03-content-model.md#changesets): an entry's drafts go from the changeset into the
/// shared draft, merged field by field with what is there (<see cref="DraftMerge"/>), and so do the structural changes that are drafts in the
/// shared draft too. What would be on the site at once is left out, with a warning.
/// </summary>
internal static class MoveOut
{
    /// <summary>The warning for a structural change that isn't moved.</summary>
    public const string ChangeLeftOut = "changeLeftOut";

    /// <returns>The changeset, locked, as the move leaves it.</returns>
    public static async ValueTask<ChangesetRow> RunAsync(OperationContext ctx, RemoveChangesetEntry op, CancellationToken ct)
    {
        // It writes the shared draft too.
        ChangesetRules.EnsureWithin(ctx.Actor, null);
        // The lock order of ADR 0022: publishing, the changeset, the entries, the places, then what the projection takes.
        await ctx.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
        var changeset = await ChangesetRules.LockAsync(ctx, op.Changeset, exclusive: false, ct).ConfigureAwait(false);
        ChangesetRules.EnsureWritable(changeset);
        changeset = await ChangesetRules.ForWriteAsync(ctx, changeset, ct).ConfigureAwait(false);
        // The pages drafted under it are projected again when its place or visibility changes for them.
        var below = await BelowAsync(ctx, op.Entry.Id, ct).ConfigureAwait(false);
        await ctx.Content.LockEntriesAsync([.. below.Append(op.Entry.Id).Order()], ct).ConfigureAwait(false);
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct, includeDeleted: true, layer: changeset.Id).ConfigureAwait(false);
        var entry = loaded.Entry;
        var created = entry.CreatedIn == changeset.Id;
        if (entry.Lifecycle != "active")
        {
            throw Fail.Validation(ValidationReason.EntryDeleted, "The entry is deleted", $"'{entry.Id}' is deleted, so it has no shared draft to move the changeset's drafts into.",
                "Restore it first (entries.restore), or remove it from the changeset without move, which throws the drafts away.");
        }
        var whole = op.Parts is null || (created && op.Parts.Contains("invariant"));
        if (created && !whole)
        {
            throw Fail.Usage(UsageReason.BadInput, $"'{entry.Id}' was created in the changeset, so its language can't be in the shared draft without the entry.", "Leave out 'parts' to move the whole entry.",
                [new ProblemError("/parts", "badInput", "The entry exists only in the changeset")]);
        }
        var parts = (whole ? loaded.AllParts : ChangesetViews.ResolveParts(ctx, loaded, op.Parts, p => p.Draft is not null)).Where(p => p.Draft is not null).ToList();
        CheckBaseRevision(op, parts);
        var changes = whole ? (await ctx.Content.GetEntryChangesAsync(entry.Id, ct).ConfigureAwait(false)).Where(c => c.ChangesetId == changeset.Id).ToList() : [];
        await EntryLimits.RequireAsync(ctx, loaded, whole ? EntryLimits.All(loaded) : [.. parts.SelectMany(EntryLimits.Of)], ct).ConfigureAwait(false);

        // Where a page that isn't published goes in the shared draft: where the changeset made it, or moved it to.
        var place = loaded.Type.IsTreePage && (created || loaded.Moved) && await ctx.Content.GetPlacementAsync(entry.Id, ct).ConfigureAwait(false) is null;
        await RequireOutsideAsync(ctx, changeset, loaded, parts, place, ct).ConfigureAwait(false);
        if (place)
        {
            await MoveEntryHandler.LockPlacementAsync(ctx, entry.SiteId!, null, loaded.CurrentParent, ct).ConfigureAwait(false);
        }
        if (!below.ToHashSet().SetEquals(await BelowAsync(ctx, entry.Id, ct).ConfigureAwait(false)))
        {
            throw Fail.Conflict(ConflictReason.ConcurrentChange, "A page was drafted under the entry meanwhile.", "Retry the call.");
        }

        if (created)
        {
            await ctx.Content.SetCreatedInAsync(entry.Id, null, ct).ConfigureAwait(false);
        }
        var shared = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct).ConfigureAwait(false);
        var leftOut = changes.Where(c => c.Kind is not (ChangeKinds.Create or ChangeKinds.Move or ChangeKinds.Visibility)).Select(c => c.Kind).ToHashSet(StringComparer.Ordinal);
        if (place)
        {
            await PlaceAsync(ctx, loaded, shared, created, ct).ConfigureAwait(false);
        }
        else if (loaded.Moved)
        {
            leftOut.Add(ChangeKinds.Move);
        }
        if (whole && loaded.VisibilityChange is { } visibility && visibility != entry.Visibility)
        {
            if (shared.AllParts.Any(p => p.Published is not null) || !ctx.Actor.HasPermission(Permissions.ContentVisibility))
            {
                leftOut.Add(ChangeKinds.Visibility);
            }
            else
            {
                await ctx.Content.SetEntryVisibilityAsync(entry.Id, visibility, ct).ConfigureAwait(false);
                var effective = VisibilityRule.Parse(entry.EffectiveVisibility).Requirements;
                ctx.Emit(EventTypes.EntryVisibilityChanged, entry.Id, null,
                    new EntryVisibilityChangedPayload(entry.Type, entry.SiteId, VisibilityRule.Parse(visibility).ToNames(), effective, loaded.WasEverLive ? effective : null),
                    AroniaJson.Context.EntryVisibilityChangedPayload);
                ctx.RecordSharedStateChange(entry.Id);
            }
        }

        // One revision for every part: a revision belongs to one layer, here the shared draft (IEventStore.IsRevisionOfAnotherLayerAsync).
        long? revision = null;
        var merges = parts.Select(part =>
        {
            var into = shared.AllParts.First(p => p.Locale == part.Locale);
            return (Part: part, Into: into, Merged: Merge(ctx, changeset, into, part));
        }).ToList();
        foreach (var (part, into, merged) in merges)
        {
            if (part.Draft!.ChangedFields.Count > 0)
            {
                await Checkpoints.WriteAsync(ctx, part, CheckpointReasons.Discard, $"Moved out of the changeset {changeset.Id}", loaded.CurrentParent, ctx.Actor.ToRef(), ctx.Now, ct).ConfigureAwait(false);
            }
            await DraftDiscards.DiscardInChangesetAsync(ctx, entry.Id, part.Locale, changeset.Id, ct).ConfigureAwait(false);
            if (merged.Taken.Count == 0 && merged.Conflicted.Count == 0 && (into.Published is not null || into.Draft is not null))
            {
                continue; // the shared draft, or what is published, has it all already
            }
            revision ??= await ctx.Content.NextRevisionAsync(entry.Id, ct).ConfigureAwait(false);
            await SaveAsync(ctx, into, part, merged, place ? loaded.CurrentParent : shared.CurrentParent, revision.Value, ct).ConfigureAwait(false);
        }
        if (whole)
        {
            await ctx.Content.DeleteChangesAsync(changeset.Id, entry.Id, null, ct).ConfigureAwait(false);
        }
        foreach (var kind in leftOut.Order(StringComparer.Ordinal))
        {
            ctx.Warn(new WriteWarning(ChangeLeftOut, $"/changes/{kind}", LeftOutMessage(entry.Id, kind)) { Entry = entry.Id });
        }
        await DraftProjection.RefreshAsync(ctx, [entry.Id, .. below], ct, moving: place).ConfigureAwait(false);
        ctx.Emit(EventTypes.ChangesetEntryRemoved, entry.Id, changeset.Id,
            new ChangesetEntryPayload(entry.Id, [.. parts.Select(p => p.IsInvariant ? null : p.Locale)], null) { MovedToShared = true }, AroniaJson.Context.ChangesetEntryPayload);
        return changeset;
    }

    private static async ValueTask<IReadOnlyList<Guid>> BelowAsync(OperationContext ctx, Guid entry, CancellationToken ct) =>
        [.. (await ctx.Content.GetDraftedChildrenAsync([entry], ct).ConfigureAwait(false)).Where(id => id != entry)];

    /// <summary>Refuses drafts that aren't those the caller read.</summary>
    private static void CheckBaseRevision(RemoveChangesetEntry op, List<PartState> parts)
    {
        long? now = parts.Count == 0 ? null : parts.Max(p => p.Draft!.Revision);
        if (op.BaseRevision is { } read && now != read)
        {
            throw Fail.Conflict(ConflictReason.RevisionMismatch,
                now is null ? $"The changeset has no draft of the entry '{op.Entry.Id}' any more; it was read at revision {read}." : $"The changeset's draft of '{op.Entry.Id}' is at revision {now}, not {read}.",
                "Read the entry's drafts again (drafts.list), and send the newest revision of the changeset's parts as baseRevision if they should still be moved.",
                fix: new ProblemFix("drafts.list", new JsonObject { ["entry"] = op.Entry.Id.ToString() }));
        }
    }

    /// <summary>
    /// Refuses what the shared draft couldn't hold: a reference to, or a place under, an entry that only the changeset has. Pages and references
    /// in the changeset that lead to the entry itself may stay, since what is in the shared draft can be reached from a changeset.
    /// </summary>
    private static async ValueTask RequireOutsideAsync(OperationContext ctx, ChangesetRow changeset, LoadedEntry loaded, List<PartState> parts, bool place, CancellationToken ct)
    {
        var needed = new Dictionary<Guid, string>();
        if (place && loaded.CurrentParent is { } parent)
        {
            needed[parent] = "/parent";
        }
        foreach (var reference in parts.SelectMany(p => ValueWalker.References(ctx.Schema, p.Schema, p.CurrentFields).Where(r => p.Draft!.ChangedFields.Contains(EntryWrites.TopField(r.Path)))))
        {
            needed.TryAdd(reference.Target, reference.Pointer);
        }
        needed.Remove(loaded.Entry.Id);
        if (needed.Count == 0)
        {
            return;
        }
        var heads = await ctx.Content.GetEntryHeadsAsync([.. needed.Keys], ct).ConfigureAwait(false);
        var only = needed.Where(n => heads.TryGetValue(n.Key, out var head) && head.CreatedIn == changeset.Id).OrderBy(n => n.Key).ToList();
        if (only.Count > 0)
        {
            throw Fail.Validation(ValidationReason.CreatedInChangeset, "The entry needs others that only the changeset has",
                $"'{loaded.Entry.Id}' refers to or is under {string.Join(", ", only.Select(n => $"'{n.Key}'"))}, created in the changeset.",
                "Move those out first (changesets.removeEntry with move), or take the references away in the changeset.",
                [.. only.Select(n => new ProblemError(n.Value, "createdInChangeset", $"'{n.Key}' exists only in the changeset") { Target = n.Key })],
                extensions: new JsonObject { ["entries"] = new JsonArray([.. only.Select(n => (JsonNode)n.Key.ToString())]) });
        }
    }

    /// <summary>Gives an unpublished page the place the changeset has it at, by the rules a move in the shared draft keeps.</summary>
    private static async ValueTask PlaceAsync(OperationContext ctx, LoadedEntry loaded, LoadedEntry shared, bool created, CancellationToken ct)
    {
        var (id, siteId, parent) = (loaded.Entry.Id, loaded.Entry.SiteId!, loaded.CurrentParent);
        var key = loaded.Moved ? loaded.Placement?.SortKey : loaded.Created?.SortKey;
        if (key is not { Length: > 0 } || (await MoveEntryHandler.SiblingsAsync(ctx, null, siteId, parent, id, ct).ConfigureAwait(false)).Any(s => s.SortKey == key))
        {
            key = FractionalIndex.Between(await ctx.Content.GetLastChildKeyAsync(siteId, parent, ct).ConfigureAwait(false), null);
        }
        if (!created)
        {
            await EntryLimits.RequireMoveAsync(ctx, shared, parent, ct).ConfigureAwait(false);
        }
        await MoveEntryHandler.CheckAsync(ctx, shared with { Placement = new PlacementRow(id, parent, key, siteId) }, toAnotherParent: created || parent != shared.CurrentParent, ct).ConfigureAwait(false);
        await MoveEntryHandler.CheckDepthAsync(ctx, shared, parent, null, ct).ConfigureAwait(false);
        await ctx.Content.SetDraftPlaceAsync(id, parent, key, ct).ConfigureAwait(false);
        ctx.RecordSharedStateChange(id);
        if (!created)
        {
            ctx.Emit(EventTypes.EntryMoved, id, new EntryMovedPayload(loaded.Entry.Type, siteId, parent, [], []), AroniaJson.Context.EntryMovedPayload);
        }
    }

    private static MergeOutcome Merge(OperationContext ctx, ChangesetRow changeset, PartState into, PartState part)
    {
        var merged = DraftMerge.Merge(Side(into), Side(part), changeset.Id, ctx.Now);
        if (merged.Unresolved.Count > 0)
        {
            throw Fail.Conflict(ConflictReason.FieldConflict,
                $"The shared draft has a conflict that isn't resolved on {string.Join(", ", merged.Unresolved.Select(f => $"'{f}'"))}{(part.IsInvariant ? "" : $" in '{part.Locale}'")}, and the changeset has another value for it.",
                "Resolve it in the shared draft first (entries.resolveConflicts), then move the entry out of the changeset.",
                [.. merged.Unresolved.Select(f => new ProblemError($"/fields/{f}", "fieldConflict", $"'{f}' has a conflict in the shared draft") { Entry = part.Part.EntryId, Locale = part.IsInvariant ? null : part.Locale })]);
        }
        foreach (var field in merged.Conflicted)
        {
            ctx.Warn(new WriteWarning("fieldConflict", $"/fields/{field}",
                $"'{field}' was changed both in the changeset and in the shared draft. The shared draft keeps its value, with a conflict that holds the changeset's: resolve it before publishing.")
            {
                Entry = part.Part.EntryId,
                Locales = part.IsInvariant ? null : [part.Locale],
            });
        }
        return merged;

        // What the draft's view differs in from what is published, and the fields only a newer model has.
        static DraftSide Side(PartState part)
        {
            if (part.Draft is not { } draft)
            {
                return DraftSide.Nothing;
            }
            var fields = part.CurrentFields;
            var changed = part.Schema.ChangedFields(fields, part.BaseFields);
            foreach (var unknown in part.UnknownChangedFields.Where(f => !changed.Contains(f)))
            {
                changed.Add(unknown);
                fields[unknown] = draft.Data[unknown]?.DeepClone();
            }
            var bases = (JsonObject)draft.Bases.DeepClone();
            foreach (var field in changed.Where(f => !bases.ContainsKey(f)))
            {
                bases[field] = part.Base?.Id.ToString();
            }
            return new DraftSide(fields, changed, bases, draft.Conflicts);
        }
    }

    /// <summary>Writes the merged draft over the shared one: it is the work of whoever wrote it in the changeset.</summary>
    private static async ValueTask SaveAsync(OperationContext ctx, PartState into, PartState from, MergeOutcome merged, Guid? parent, long revision, CancellationToken ct)
    {
        var data = into.RawCurrent;
        foreach (var field in merged.Taken)
        {
            data[field] = merged.Fields[field]?.DeepClone();
        }
        var draft = new DraftRow(into.Part.EntryId, into.Locale, null, revision, data, into.IsInvariant ? parent : null, merged.ChangedFields, merged.Bases, merged.Conflicts, from.Draft!.UpdatedBy, ctx.Now);
        var part = into with { Part = ViewRevisions.Bump(into.Part, merged.Taken, revision, ctx.Now) };
        await ctx.Content.UpdatePartAsync(part.Part, ct).ConfigureAwait(false);
        var saved = await EntryWrites.SaveDraftAsync(ctx, part, (part with { Draft = draft }).RawCurrent, parent, revision, ct, merged.Taken, merged: draft).ConfigureAwait(false);
        EntryWrites.EmitDraftSaved(ctx, into.Part.EntryId, part with { Draft = saved }, revision, saved?.ChangedFields ?? [], merged.Taken.Concat(merged.Conflicted));
    }

    private static string LeftOutMessage(Guid entry, string kind) => kind switch
    {
        ChangeKinds.Move => $"The page '{entry}' is published, so moving it in the shared draft would move it on the site now. The changeset's move was dropped: move it again (entries.move) when it should go.",
        ChangeKinds.Visibility => $"The changeset's visibility for '{entry}' was dropped: a published entry's changes on the site at once, and any other needs the permission '{Permissions.ContentVisibility}'. Set it again (entries.setVisibility) when it should change.",
        ChangeKinds.Unpublish => $"The changeset would have unpublished '{entry}'. That can't wait in the shared draft, so it was dropped.",
        _ => $"The changeset would have deleted '{entry}'. That can't wait in the shared draft, so it was dropped.",
    };
}
