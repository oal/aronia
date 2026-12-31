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
/// <c>changesets.removeEntry</c> with <c>move</c> (docs/spec/03-content-model.md#changesets-planned-and-reviewable-changes): an entry's drafts go from the changeset into the
/// shared draft, merged field by field with what is there (<see cref="DraftMerge"/>), and so do the structural changes that are drafts in the
/// shared draft too, when the whole entry moves. What would be on the site at once is left out, with a warning, but never a restriction on who
/// may read the entry: then the move is refused.
/// </summary>
internal static class MoveOut
{
    /// <summary>The warning for a structural change that isn't moved.</summary>
    public const string ChangeLeftOut = "changeLeftOut";

    /// <summary>The warning that more people may read the entry in the shared draft than in the changeset, or than before.</summary>
    public const string WiderReaders = "widerReaders";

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
        var place = whole && loaded.Type.IsTreePage && (created || loaded.Moved) && await ctx.Content.GetPlacementAsync(entry.Id, ct).ConfigureAwait(false) is null;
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
        var visibility = await VisibilityAsync(ctx, loaded, shared, created, whole, place, ct).ConfigureAwait(false);
        var leftOut = changes.Where(c => c.Kind is not (ChangeKinds.Create or ChangeKinds.Move or ChangeKinds.Visibility)).Select(c => c.Kind).ToHashSet(StringComparer.Ordinal);
        if (place)
        {
            await PlaceAsync(ctx, loaded, shared, created, ct).ConfigureAwait(false);
        }
        else if (whole && loaded.Moved)
        {
            leftOut.Add(ChangeKinds.Move);
        }
        if (visibility is not null)
        {
            await ctx.Content.SetEntryVisibilityAsync(entry.Id, visibility.Encoded, ct).ConfigureAwait(false);
            var effective = VisibilityRule.Parse(entry.EffectiveVisibility).Requirements;
            ctx.Emit(EventTypes.EntryVisibilityChanged, entry.Id, null,
                new EntryVisibilityChangedPayload(entry.Type, entry.SiteId, visibility.ToNames(), effective, loaded.WasEverLive ? effective : null),
                AroniaJson.Context.EntryVisibilityChangedPayload);
            ctx.RecordSharedStateChange(entry.Id);
        }
        else if (whole && loaded.Visibility != entry.Visibility)
        {
            leftOut.Add(ChangeKinds.Visibility);
        }

        // One revision for every part: a revision belongs to one layer, here the shared draft (IEventStore.IsRevisionOfAnotherLayerAsync).
        long? revision = null;
        var merges = Merges(ctx, changeset, loaded.Type, shared, parts);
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
            ctx.Warn(new WriteWarning(ChangeLeftOut, $"/changes/{kind}", kind == ChangeKinds.PublishUntil ? EndLeftOutMessage(entry.Id, changes) : LeftOutMessage(entry.Id, kind)) { Entry = entry.Id });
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

    /// <summary>
    /// The visibility the entry takes along into the shared draft, or null when none does. The shared draft holds one only for an entry that
    /// isn't published. A narrower one that would be left behind refuses the move, since the entry's texts would then go to more readers than
    /// the changeset gives them. It asks for what <c>entries.setVisibility</c> asks for: the permission in every place it leaves and lands, and a
    /// confirm token when more people may read it than in the changeset or than before, whatever restricts it there: the entry, or a page above it.
    /// </summary>
    private static async ValueTask<VisibilityRule?> VisibilityAsync(OperationContext ctx, LoadedEntry loaded, LoadedEntry shared, bool created, bool whole, bool place, CancellationToken ct)
    {
        var entry = loaded.Entry;
        var own = VisibilityRule.Parse(entry.Visibility);
        var rule = loaded.Visibility == entry.Visibility ? null : VisibilityRule.Parse(loaded.Visibility);
        if (rule is not null && (!whole || shared.AllParts.Any(p => p.Published is not null)))
        {
            if (!own.Implies(rule))
            {
                throw Fail.Validation(ValidationReason.VisibilityLeftOut, "The entry's visibility can't go along",
                    $"In the changeset fewer may read '{entry.Id}' ({rule.Describe()}) than outside it ({own.Describe()}), and {(whole ? "a published entry's visibility can't wait in the shared draft" : "its visibility stays there when a part moves alone")}.",
                    "Set the visibility outside the changeset first (entries.setVisibility), or set it back in the changeset, then move the entry out.",
                    [new ProblemError("/changes/visibility", "visibilityLeftOut", "The visibility is narrower in the changeset")]);
            }
            rule = null;
        }
        var parent = place ? loaded.CurrentParent : shared.CurrentParent;
        var there = await AudienceAsync(ctx, loaded, loaded.Visibility, loaded.CurrentParent, ct).ConfigureAwait(false);
        var before = created ? there : await AudienceAsync(ctx, shared, entry.Visibility, shared.CurrentParent, ct).ConfigureAwait(false);
        var after = await AudienceAsync(ctx, shared, (rule ?? own).Encoded, parent, ct).ConfigureAwait(false);
        ctx.Observe($"readers:{entry.Id}", $"{there.Rule.Encoded}>{before.Rule.Encoded}>{after.Rule.Encoded}");
        var widens = after.Rule.Widens(there.Rule) || after.Rule.Widens(before.Rule);
        if (rule is not null || widens)
        {
            IReadOnlyList<string> needed = [Permissions.ContentVisibility];
            var locales = EntryLimits.All(loaded);
            // Where it leaves: the changeset's place, and the shared draft's own.
            await EntryLimits.RequireAsync(ctx, loaded, locales, ct, needed).ConfigureAwait(false);
            if (!created)
            {
                await EntryLimits.RequireAsync(ctx, shared, locales, ct, needed).ConfigureAwait(false);
            }
            // Where it lands. The pages above it are the shared draft's: the changeset may have moved them.
            if (place)
            {
                await EntryLimits.RequireUnderAsync(ctx, entry.Id, entry.SiteId, loaded.Type.Key, entry.CreatedBy.Id, parent, null, locales, ct, needed).ConfigureAwait(false);
            }
            else if (!loaded.Type.IsTreePage)
            {
                await EntryLimits.RequireAsync(ctx, loaded with { Invariant = loaded.Invariant with { Layer = null } }, locales, ct, needed).ConfigureAwait(false);
            }
        }
        if (widens)
        {
            var inChangeset = after.Rule.Widens(there.Rule);
            var from = inChangeset ? there : before;
            var restricting = from.Parents.Where(p => !after.Rule.Implies(Visibilities.Effective(p.Type, p.Visibility, null)))
                .Where(p => ctx.Actor.ReadsContent && ctx.Actor.ReadsSite(p.Entry.SiteId))
                .Select(p => new ReadersRestriction(p.Entry.Id, EntryLoader.Title(p.Type, p.CurrentFields(FindEntriesHandler.SummaryLocale(ctx, p))))).ToList();
            var by = restricting.Count == 0 ? "" : $" The restriction comes from {string.Join(", ", restricting.Select(r => r.Title is { } title ? $"'{title}' ({r.Entry})" : $"'{r.Entry}'"))}.";
            var message = $"{(inChangeset ? "In the changeset" : "In the shared draft until now,")} {from.Rule.Describe()} may read the entry. In the shared draft {after.Rule.Describe()} may, once it is published.{by}";
            ctx.Warn(new WriteWarning(WiderReaders, null, message)
            {
                Entry = entry.Id,
                Readers = new ReadersChange(inChangeset ? "changeset" : "shared", from.Rule.Requirements, after.Rule.Requirements, restricting),
            });
            ctx.RequireConfirmation(NeedsConfirmationReason.ConfirmTokenRequired, "Making content more public needs confirming", message);
        }
        return rule;
    }

    /// <summary>
    /// Who may read an entry in a layer once it is published there: its own visibility, its type's minimum, and those of the pages above it as
    /// the layer has them, published or not.
    /// </summary>
    private static async ValueTask<(VisibilityRule Rule, List<LoadedEntry> Parents)> AudienceAsync(OperationContext ctx, LoadedEntry loaded, string own, Guid? parent, CancellationToken ct)
    {
        var rule = Visibilities.Effective(loaded.Type, own, null);
        var parents = new List<LoadedEntry>();
        var above = loaded.Type.IsTreePage ? parent : null;
        while (above is { } id && id != loaded.Entry.Id && parents.All(p => p.Entry.Id != id))
        {
            var page = await EntryLoader.LoadAsync(ctx, new EntryRef(id), lockEntry: false, ct, includeDeleted: true, layer: loaded.Layer).ConfigureAwait(false);
            rule = rule.And(Visibilities.Effective(page.Type, page.Visibility, null));
            parents.Add(page);
            above = page.CurrentParent;
        }
        return (rule, parents);
    }

    /// <summary>
    /// Each part's drafts merged. A matched list has the same items in every language, so one language's items are never taken where another
    /// keeps its own: then the list is a conflict in each language the changeset changed it in, and a person decides. A language the shared
    /// draft doesn't have yet starts from the shared draft's items there, with the texts the changeset has for them.
    /// </summary>
    private static List<(PartState Part, PartState Into, MergeOutcome Merged)> Merges(OperationContext ctx, ChangesetRow changeset, ContentTypeSchema type, LoadedEntry shared, List<PartState> parts)
    {
        List<(PartState Part, PartState Into, MergeOutcome Merged)> All(IReadOnlySet<string>? decide) =>
            [.. parts.Select(part =>
            {
                var into = shared.AllParts.First(p => p.Locale == part.Locale);
                var (here, moved) = (Side(into), Side(part));
                if (decide is not null && IsNew(part, into))
                {
                    here = here with { Fields = Started(here.Fields, part, decide) };
                    moved = moved with { ChangedFields = [.. moved.ChangedFields.Union(decide)] };
                }
                return (part, into, DraftMerge.Merge(here, moved, changeset.Id, ctx.Now, decide));
            })];

        var merges = All(null);
        var decide = type.Fields.Where(f => type.HasVariants && f.IsMatchedList(MatchedContext.Entry) && Apart(f)).Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
        if (decide.Count > 0)
        {
            merges = All(decide);
        }
        foreach (var (part, _, merged) in merges)
        {
            Tell(ctx, part, merged);
        }
        return merges;

        // Whether the languages would have different items in a list after the move.
        bool Apart(FieldSchema field)
        {
            var existing = shared.Variants.Values.Where(v => v.Exists).ToList();
            var arriving = merges.Where(m => IsNew(m.Part, m.Into) || m.Merged.Taken.Contains(field.Key)).ToList();
            if (existing.Count == 0 || arriving.Count == 0)
            {
                return false;
            }
            if (merges.Any(m => m.Merged.Conflicted.Contains(field.Key)))
            {
                return true;
            }
            var first = arriving[0].Part.CurrentFields[field.Key];
            return existing.Where(v => arriving.All(m => m.Into.Locale != v.Locale)).Concat(arriving.Skip(1).Select(m => m.Part))
                .Any(v => !SameItems(field, first, v.CurrentFields[field.Key]));
        }

        // A language the shared draft doesn't have yet.
        static bool IsNew(PartState part, PartState into) => !part.IsInvariant && !into.Exists;

        // The new language's lists with the shared draft's items, and the changeset's texts for those it has.
        JsonObject Started(JsonObject fields, PartState part, IReadOnlySet<string> decide)
        {
            var own = part.CurrentFields;
            var from = shared.Variants.Values.Where(v => v.Exists).OrderBy(v => v.Locale, StringComparer.Ordinal).First().CurrentFields;
            foreach (var field in type.Fields.Where(f => decide.Contains(f.Key)))
            {
                var list = own[field.Key] as JsonArray;
                fields[field.Key] = MatchedLists.Carry(ctx.Schema, field, MatchedContext.Entry, list, from[field.Key] as JsonArray, list).List;
            }
            return fields;
        }

        // Whether carrying one language's list over another's changes nothing there.
        bool SameItems(FieldSchema field, JsonNode? from, JsonNode? list) =>
            !MatchedLists.Carry(ctx.Schema, field, MatchedContext.Entry, list as JsonArray, from as JsonArray, list as JsonArray).Changed;
    }

    /// <summary>What the draft's view differs in from what is published, the values kept under its markers, and the fields only a newer model has.</summary>
    private static DraftSide Side(PartState part)
    {
        var fields = part.CurrentFields;
        if (part.Draft is not { } draft)
        {
            return DraftSide.Nothing with { Fields = fields };
        }
        var changed = part.Schema.ChangedFields(fields, part.BaseFields);
        foreach (var unknown in part.UnknownChangedFields.Where(f => !changed.Contains(f)))
        {
            changed.Add(unknown);
            fields[unknown] = draft.Data[unknown]?.DeepClone();
        }
        changed.AddRange(Conflicts.Kept(draft.Conflicts).Where(f => !changed.Contains(f)));
        var bases = (JsonObject)draft.Bases.DeepClone();
        foreach (var field in changed.Where(f => !bases.ContainsKey(f)))
        {
            bases[field] = part.Base?.Id.ToString();
        }
        return new DraftSide(fields, changed, bases, draft.Conflicts);
    }

    /// <summary>Refuses a merge that would need a value decided first, and warns of the fields it leaves in conflict.</summary>
    private static void Tell(OperationContext ctx, PartState part, MergeOutcome merged)
    {
        foreach (var (fields, where) in new[] { (merged.Unresolved, "shared draft"), (merged.UnresolvedMoved, "changeset") })
        {
            if (fields.Count > 0)
            {
                throw Fail.Conflict(ConflictReason.FieldConflict,
                    $"The {where} has a conflict that isn't resolved on {string.Join(", ", fields.Select(f => $"'{f}'"))}{(part.IsInvariant ? "" : $" in '{part.Locale}'")}, and the shared draft and the changeset have different values for it.",
                    $"Resolve it in the {where} first (drafts.resolveConflicts), then move the entry out of the changeset.",
                    [.. fields.Select(f => new ProblemError($"/fields/{f}", "fieldConflict", $"'{f}' has a conflict in the {where}") { Entry = part.Part.EntryId, Locale = part.IsInvariant ? null : part.Locale })]);
            }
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
    }

    /// <summary>Writes the merged draft over the shared one: it is the work of whoever wrote it in the changeset.</summary>
    private static async ValueTask SaveAsync(OperationContext ctx, PartState into, PartState from, MergeOutcome merged, Guid? parent, long revision, CancellationToken ct)
    {
        var data = into.RawCurrent;
        // A language that is new here has only what the merge gives it.
        List<string> written = into.Exists ? [.. merged.Taken] : [.. merged.Taken.Union(merged.Conflicted)];
        foreach (var field in written)
        {
            data[field] = merged.Fields[field]?.DeepClone();
        }
        // The merge stays carried only when both the changeset's draft and the shared draft were.
        var carriedOnly = from.Draft!.CarriedOnly && (into.Draft is null || into.Draft.CarriedOnly);
        var draft = new DraftRow(into.Part.EntryId, into.Locale, null, revision, data, into.IsInvariant ? parent : null, merged.ChangedFields, merged.Bases, merged.Conflicts, from.Draft.UpdatedBy, ctx.Now)
        {
            CarriedOnly = carriedOnly,
        };
        var part = into with { Part = ViewRevisions.Bump(into.Part, written, revision, ctx.Now) };
        await ctx.Content.UpdatePartAsync(part.Part, ct).ConfigureAwait(false);
        var saved = await EntryWrites.SaveDraftAsync(ctx, part, (part with { Draft = draft }).RawCurrent, parent, revision, ct, written, merged: draft, carriedOnly: carriedOnly).ConfigureAwait(false);
        EntryWrites.EmitDraftSaved(ctx, into.Part.EntryId, part with { Draft = saved }, revision, saved?.ChangedFields ?? [], merged.Taken.Concat(merged.Conflicted));
    }

    /// <summary>The end times the changeset would have set. Only what is published has one, so the shared draft can't hold them.</summary>
    private static string EndLeftOutMessage(Guid entry, IEnumerable<ChangeRow> changes)
    {
        var times = changes.Where(c => c.Kind == ChangeKinds.PublishUntil).OrderBy(c => c.Locale, StringComparer.Ordinal)
            .Select(c => (EntryLoader.ParsePublishUntil(c.Payload) is { } until ? $"to {until.UtcDateTime:O}" : "to none") + (c.Locale is { } locale ? $" in '{locale}'" : ""));
        return $"The changeset would have set the end time of '{entry}' {string.Join(" and ", times)}. That can't wait in the shared draft, so it was dropped: give it with publishUntil when the entry is published, or set it on a published entry (entries.setPublishUntil).";
    }

    private static string LeftOutMessage(Guid entry, string kind) => kind switch
    {
        ChangeKinds.Move => $"The page '{entry}' is published, so moving it in the shared draft would move it on the site now. The changeset's move was dropped: move it again (entries.move) when it should go.",
        ChangeKinds.Visibility => $"The changeset's visibility for '{entry}' was dropped: a published entry's changes on the site at once. Set it again (entries.setVisibility) when it should change.",
        ChangeKinds.Unpublish => $"The changeset would have unpublished '{entry}'. That can't wait in the shared draft, so it was dropped.",
        ChangeKinds.Restore => $"The changeset would have restored '{entry}', which isn't deleted any more, so that was dropped.",
        _ => $"The changeset would have deleted '{entry}'. That can't wait in the shared draft, so it was dropped.",
    };
}
