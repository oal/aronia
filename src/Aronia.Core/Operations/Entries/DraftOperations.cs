using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Aronia.Content;
using Aronia.Events;
using Aronia.Json;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

[Operation("drafts.list", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "List an entry's drafts in every layer: the shared draft and each open changeset's, per part, with the changed fields, conflicts, revision, and who last wrote it and when, and the changes unfinished changesets record without a draft (unpublish, delete, move, restore, visibility, publishUntil).")]
[HttpEndpoint("GET", "entries/{entry}/drafts")]
[OperationExample("Where an entry is being changed", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" }""")]
[OperationReasons(NotFoundReason.Entry)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ListDrafts : IOperation<DraftList>
{
    public required EntryRef Entry { get; init; }
}

/// <summary>
/// An entry's drafts, the shared draft's parts first, then each changeset's (most recently written first), and the
/// changes unfinished changesets record without a draft.
/// </summary>
public sealed record DraftList(Guid Entry, IReadOnlyList<DraftView> Items, IReadOnlyList<LayerChange> Changes);

/// <summary>
/// A change an unfinished changeset records about an entry without a draft of it: the changeset, the part
/// (<see cref="Locale"/> null for the whole entry) and the kind (<c>move</c>, <c>unpublish</c>, <c>delete</c>,
/// <c>restore</c>, <c>visibility</c> or <c>publishUntil</c>).
/// </summary>
public sealed record LayerChange(DraftLayer Changeset, string? Locale, string Kind);

/// <summary>
/// One part's draft in a layer: <see cref="Changeset"/> null for the shared draft (else the changeset, with its title,
/// kind, state and owner: an agent's changeset has no title, surfaces name it from its owner), the part
/// (<see cref="Locale"/> null for the invariant part), what it changes, its conflicts, and its last write.
/// </summary>
public sealed record DraftView(
    DraftLayer? Changeset,
    string? Locale,
    long Revision,
    IReadOnlyList<string> ChangedFields,
    int Conflicts,
    ActorView UpdatedBy,
    DateTimeOffset UpdatedAt);

public sealed record DraftLayer(Guid Id, string Title, string Kind, string State, ActorView Owner);

internal sealed class ListDraftsHandler : IOperationHandler<ListDrafts, DraftList>
{
    public async ValueTask<DraftList> Handle(ListDrafts op, OperationContext ctx, CancellationToken ct)
    {
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct).ConfigureAwait(false);
        var drafts = await ctx.Content.GetDraftsAsync(loaded.Entry.Id, ct).ConfigureAwait(false);
        var changes = (await ctx.Content.GetEntryChangesAsync(loaded.Entry.Id, ct).ConfigureAwait(false))
            .Where(c => c.Kind != ChangeKinds.Create)
            .ToList();
        var ids = drafts.Select(d => d.ChangesetId).OfType<Guid>().Concat(changes.Select(c => c.ChangesetId)).Distinct().ToList();
        var changesets = new Dictionary<Guid, ChangesetRow>();
        foreach (var (id, row) in await ctx.Content.GetChangesetsAsync(ids, ct).ConfigureAwait(false))
        {
            if (row.State is not (ChangesetStates.Published or ChangesetStates.Abandoned))
            {
                changesets[id] = row;
            }
        }
        var kept = drafts.Where(d => d.ChangesetId is null || changesets.ContainsKey(d.ChangesetId.Value)).ToList();
        var keptChanges = changes.Where(c => changesets.ContainsKey(c.ChangesetId)).ToList();
        var names = await ActorNames.LoadAsync(ctx, kept.Select(d => d.UpdatedBy.Id).Concat(changesets.Values.Select(c => c.Owner.Id)), ct).ConfigureAwait(false);
        DraftLayer Layer(Guid id) => new(id, changesets[id].Title, changesets[id].Kind, changesets[id].State, names.View(changesets[id].Owner));
        var items = kept
            .OrderBy(d => d.ChangesetId is not null)
            .ThenByDescending(d => d.ChangesetId is { } c ? changesets[c].UpdatedAt : d.UpdatedAt)
            .ThenBy(d => d.ChangesetId)
            .ThenBy(d => d.Locale, StringComparer.Ordinal)
            .Select(d => new DraftView(
                d.ChangesetId is { } c ? Layer(c) : null,
                d.Locale.Length == 0 ? null : d.Locale, d.Revision, d.ChangedFields, d.Conflicts.Count, names.View(d.UpdatedBy), d.UpdatedAt))
            .ToList();
        var listed = keptChanges
            .OrderByDescending(c => changesets[c.ChangesetId].UpdatedAt)
            .ThenBy(c => c.ChangesetId)
            .ThenBy(c => c.Kind, StringComparer.Ordinal)
            .ThenBy(c => c.Locale, StringComparer.Ordinal)
            .Select(c => new LayerChange(Layer(c.ChangesetId), c.Locale, c.Kind))
            .ToList();
        return new DraftList(loaded.Entry.Id, items, listed);
    }
}

[Operation("drafts.discard", Effect = Effect.Write, Scope = Scopes.ContentWrite, Destructive = true,
    Summary = "Throw away an entry's draft in a layer (the shared draft, or a changeset's), every part or one locale's: each part's draft is saved as a checkpoint first (reason discard), so entries.restoreVersion can bring it back. The dry run shows what would be lost. An entry a changeset created is removed with changesets.removeEntry instead.")]
[HttpEndpoint("POST", "entries/{entry}/drafts/discard")]
[OperationExample("Discard the shared draft", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "target": "shared" }""")]
[OperationExample("Discard a changeset's nb draft", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "locale": "nb" }""")]
[OperationReasons(NotFoundReason.Entry, NotFoundReason.Draft, NotFoundReason.Changeset, ConflictReason.ChangesetNotOpen, UsageReason.BadInput, RefusedReason.DraftLeased)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DiscardDraft : IOperation<DraftDiscardResult>, IValidatableOperation
{
    public required EntryRef Entry { get; init; }

    /// <summary>The changeset whose draft to discard; without it, the shared draft (or an agent's per-client changeset).</summary>
    public Guid? Changeset { get; init; }

    /// <summary><c>"shared"</c> discards the shared draft even for an agent client.</summary>
    public string? Target { get; init; }

    /// <summary>Only this part: <c>invariant</c> or a locale. Every part with a draft in the layer when left out.</summary>
    public string? Locale { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        foreach (var error in WriteTargets.Validate(Target))
        {
            yield return error;
        }
        if (Entry.Version is not null)
        {
            yield return new ProblemError("/entry", "badRef", "a draft is discarded by the entry's plain id");
        }
    }
}

/// <summary>What a discard threw away: per part, the fields it changed and its conflicts, and the checkpoint that keeps it.</summary>
public sealed record DraftDiscardResult(Guid Entry, WriteTarget Target, IReadOnlyList<DiscardedPart> Parts) : IWarningResult
{
    /// <summary><c>leasedBy</c> when someone else holds an edit lease on a part discarded.</summary>
    public IReadOnlyList<WriteWarning> Warnings { get; init; } = [];

    object IWarningResult.WithWarnings(IReadOnlyList<WriteWarning> warnings) => this with { Warnings = warnings };
}

public sealed record DiscardedPart(string? Locale, IReadOnlyList<string> ChangedFields, int Conflicts, VersionSummary? Checkpoint);

/// <summary>
/// drafts.discard. Why a checkpoint first: a discard is the one draft write that loses work (every other write keeps the
/// draft as it stood through the autosave history), and a person discarding by mistake should get it back the way they
/// get back any earlier state, with entries.restoreVersion. A part whose draft changes nothing has nothing to keep.
/// </summary>
internal sealed class DiscardDraftHandler : IOperationHandler<DiscardDraft, DraftDiscardResult>
{
    public async ValueTask<DraftDiscardResult> Handle(DiscardDraft op, OperationContext ctx, CancellationToken ct)
    {
        var target = await WriteTargets.ResolveAsync(ctx, op.Changeset, op.Target, ct, entry: op.Entry.Id).ConfigureAwait(false);
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct, layer: target.Layer).ConfigureAwait(false);
        if (target.Changeset is { } created && loaded.Entry.CreatedIn == created.Id)
        {
            throw Fail.Usage(UsageReason.BadInput, $"The entry '{loaded.Entry.Id}' was made in the changeset {ChangesetLabels.Of(created)}: it has no draft to go back from.",
                "Remove it from the changeset with changesets.removeEntry.");
        }
        IReadOnlyList<string>? names = op.Locale is null ? null : [op.Locale];
        var parts = ChangesetViews.ResolveParts(ctx, loaded, names, p => p.Draft is not null)
            .Where(p => p.Draft is { } d && (d.ChangedFields.Count > 0 || d.Conflicts.Count > 0 || (target.Layer is not null && p.Published is not null)))
            .ToList();
        if (parts.Count == 0)
        {
            throw Fail.NotFound(NotFoundReason.Draft,
                $"The entry '{loaded.Entry.Id}' has no changes to discard {(target.Changeset is { } c ? $"in the changeset {ChangesetLabels.Of(c)}" : "in the shared draft")}{(op.Locale is null ? "" : $" for '{op.Locale}'")}.");
        }
        long? revision = null;
        var discarded = new List<DiscardedPart>();
        var actorNames = await ActorNames.LoadAsync(ctx, [ctx.Actor.Id], ct).ConfigureAwait(false);
        // Discarding one language of a matched list keeps its items as the other languages have them (rule 9); discarding
        // all parts, or one with no other language to match, discards everything.
        IReadOnlyList<ChangeRow>? entryChanges = null;
        string? sourceLocale = null;
        if (op.Locale is { } requestedLocale && requestedLocale != "invariant" && loaded.Type.HasMatchedList && loaded.Type.HasVariants)
        {
            if (target.Changeset is not null)
            {
                entryChanges = ctx.PlanEntries is { } planned
                    ? await planned.ChangesAsync(ctx, loaded.Entry.Id, ct).ConfigureAwait(false)
                    : await ctx.Content.GetEntryChangesAsync(loaded.Entry.Id, ct).ConfigureAwait(false);
            }
            sourceLocale = new MatchedWrites.Context(ctx.Schema, loaded, target, entryChanges, ctx).SourceLocale(requestedLocale);
        }
        foreach (var part in parts)
        {
            var draft = part.Draft!;
            VersionRow? checkpoint = null;
            if (draft.ChangedFields.Count > 0)
            {
                checkpoint = await Checkpoints.WriteAsync(ctx, part, CheckpointReasons.Discard, null, loaded.CurrentParent, ctx.Actor.ToRef(), ctx.Now, ct, now: loaded).ConfigureAwait(false);
            }
            if (!part.IsInvariant && sourceLocale is not null && part.Locale == op.Locale)
            {
                await DiscardMatchedPartAsync(ctx, loaded, part, sourceLocale, target, ct).ConfigureAwait(false);
            }
            else if (target.Changeset is { } changeset)
            {
                await DraftDiscards.DiscardInChangesetAsync(ctx, loaded.Entry.Id, part.Locale, changeset.Id, ct).ConfigureAwait(false);
            }
            else
            {
                revision ??= await ctx.Content.NextRevisionAsync(loaded.Entry.Id, ct).ConfigureAwait(false);
                await DraftDiscards.DiscardSharedAsync(ctx, part, draft, revision.Value, ct).ConfigureAwait(false);
            }
            ctx.Emit(EventTypes.EntryDraftDiscarded, loaded.Entry.Id, target.Layer,
                new DraftDiscardedPayload(part.IsInvariant ? null : part.Locale, draft.ChangedFields, checkpoint?.Id), AroniaJson.Context.DraftDiscardedPayload);
            discarded.Add(new DiscardedPart(part.IsInvariant ? null : part.Locale, draft.ChangedFields, draft.Conflicts.Count,
                checkpoint is null ? null : Checkpoints.Summary(checkpoint, [], actorNames)));
        }
        await DraftProjection.RefreshAsync(ctx, loaded.Entry.Id, ct).ConfigureAwait(false);
        return new DraftDiscardResult(loaded.Entry.Id, target.ToResult(), discarded);
    }

    /// <summary>
    /// Discards one language's draft of a matched list: its published texts come back, while its items stay as the
    /// other languages in the layer have them, with the published texts for items published before and defaults for
    /// items added since. The aligned part is saved through <see cref="DraftCompletion.CompleteAsync"/> and is deleted
    /// when nothing remains changed.
    /// </summary>
    private static async ValueTask DiscardMatchedPartAsync(OperationContext ctx, LoadedEntry loaded, PartState part, string sourceLocale,
        ResolvedTarget target, CancellationToken ct)
    {
        var type = loaded.Type;
        var baseFields = part.BaseFields;
        var sourceFields = loaded.Variant(sourceLocale)!.CurrentFields;
        var result = (JsonObject)baseFields.DeepClone();
        var publishedTexts = MatchedLists.KeyedNodes(ctx.Schema, part.Schema, baseFields).Select(n => (JsonNode)n.DeepClone()).ToList();
        foreach (var field in type.Fields.Where(f => f.IsMatchedList(MatchedContext.Entry)))
        {
            var published = baseFields[field.Key] as JsonArray;
            var other = new JsonArray();
            foreach (var node in published ?? []) other.Add(node?.DeepClone());
            foreach (var node in publishedTexts) other.Add(node.DeepClone());
            result[field.Key] = MatchedLists.Carry(ctx.Schema, field, MatchedContext.Entry, other, sourceFields[field.Key] as JsonArray, other).List;
        }
        // The matched list decides a key: a node that moved into it leaves any ordinary list, even with its published texts.
        var matchedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in type.Fields.Where(f => f.IsMatchedList(MatchedContext.Entry)))
        {
            if (result[field.Key] is JsonArray list)
            {
                matchedKeys.UnionWith(MatchedLists.IndexItems(ctx.Schema, field, MatchedContext.Entry, list).Keys);
            }
        }
        foreach (var field in part.Schema.Fields)
        {
            if (!field.IsMatchedList(MatchedContext.Entry) && result.TryGetPropertyValue(field.Key, out var value))
            {
                result[field.Key] = MatchedLists.PruneKeys(ctx.Schema, field, MatchedContext.Entry, value, matchedKeys.Contains);
            }
        }
        ComponentKeys.CheckUnique(ctx.Schema, part.Schema, result);
        var resultChanged = part.Schema.ChangedFields(result, baseFields);
        var oldChanged = part.Schema.ChangedFields(part.CurrentFields, baseFields);
        if (resultChanged.Count == 0 && target.Layer is not null)
        {
            await DraftDiscards.DiscardInChangesetAsync(ctx, loaded.Entry.Id, part.Locale, target.Changeset!.Id, ct).ConfigureAwait(false);
            return;
        }
        // The old draft is thrown away, not saved again: no conflict markers or bases carry into the aligned draft.
        var cleared = part with { Draft = null };
        var changed = target.Layer is null
            ? resultChanged.Count == 0 ? oldChanged : [.. oldChanged.Union(resultChanged, StringComparer.Ordinal)]
            : resultChanged;
        await DraftCompletion.CompleteAsync(ctx, target, loaded.Entry.Id, _ =>
        {
            var write = new DraftCompletion.PartWrite(cleared, result, resultChanged, target.Layer is null ? changed : resultChanged)
            {
                RowFields = changed,
            };
            return new ValueTask<DraftCompletion.Plan>(new DraftCompletion.Plan(loaded, loaded.CurrentParent, [write], DraftLocale: part.Locale));
        }, ct).ConfigureAwait(false);
    }

}

/// <summary>
/// Throwing drafts away: a shared draft (drafts.discard, changesets.addEntry's discardShared and move), a changeset's
/// draft (drafts.discard, changesets.removeEntry) and an entry a changeset made (changesets.removeEntry). Each is a write
/// to the part, so it checks the part's edit leases first (<see cref="EditLeases.CheckWriteAsync"/>).
/// </summary>
internal static class DraftDiscards
{
    /// <summary>
    /// Discards a part's shared draft: its authoring view goes back to the published version. With
    /// <paramref name="alignMatched"/>, a matched list keeps the items the layer's other languages have, as
    /// <c>drafts.discard</c> does for one language, instead of leaving the shared drafts out of step.
    /// </summary>
    public static async ValueTask DiscardSharedAsync(OperationContext ctx, PartState part, DraftRow shared, long revision, CancellationToken ct,
        bool alignMatched = false)
    {
        ChangesetRules.EnsureWithin(ctx.Actor, null);
        await EntryLimits.RequireAsync(ctx, part.Part.EntryId, null, EntryLimits.Of(part), ct).ConfigureAwait(false);
        await EditLeases.CheckWriteAsync(ctx, part.Part.EntryId, part.Locale, null, ct).ConfigureAwait(false);
        if (alignMatched && !part.IsInvariant && part.Schema.Type.HasMatchedList && part.Schema.Type.HasVariants
            && await AlignMatchedSharedAsync(ctx, part, shared, revision, ct).ConfigureAwait(false))
        {
            return;
        }
        var sharedView = part.Schema.Upgrade(Drafts.Overlay((JsonObject?)part.Base?.Data.DeepClone() ?? part.Schema.CreateDefaults(), shared.Data, shared.ChangedFields));
        var viewChanged = part.Schema.ChangedFields(part.BaseFields, sharedView);
        if (part.Published is null)
        {
            // An unpublished part keeps an empty shared draft, so it stays an unpublished part with no changes.
            await ctx.Content.SaveDraftAsync(shared with
            {
                Data = (JsonObject?)part.Base?.Data.DeepClone() ?? part.Schema.CreateDefaults(), ChangedFields = [], Bases = [], Conflicts = [], Revision = revision, UpdatedAt = ctx.Now,
            }, ct).ConfigureAwait(false);
            await ctx.Content.ReplaceDraftReferencesAsync(part.Part.EntryId, part.Locale, null, [], ct).ConfigureAwait(false);
            await ctx.Content.RecordBesideAsync(part.Part.EntryId, null, revision, ct).ConfigureAwait(false);
        }
        else
        {
            await ctx.Content.DeleteDraftAsync(part.Part.EntryId, part.Locale, null, ct).ConfigureAwait(false);
        }
        await ctx.Content.UpdatePartAsync(ViewRevisions.Bump(part.Part, viewChanged, revision, ctx.Now), ct).ConfigureAwait(false);
        ctx.Emit(EventTypes.EntryDraftSaved, part.Part.EntryId,
            new DraftSavedPayload(part.IsInvariant ? null : part.Locale, revision, [], viewChanged), AroniaJson.Context.DraftSavedPayload);
    }

    /// <summary>
    /// Aligns a shared draft being discarded with the items the shared layer's other languages have, restoring its
    /// published texts. Returns true when an aligned draft was saved.
    /// </summary>
    private static async ValueTask<bool> AlignMatchedSharedAsync(OperationContext ctx, PartState part, DraftRow shared, long revision, CancellationToken ct)
    {
        var entry = await EntryLoader.LoadAsync(ctx, new EntryRef(part.Part.EntryId), lockEntry: false, ct).ConfigureAwait(false);
        var target = entry.Variant(part.Locale);
        var sourceLocale = new MatchedWrites.Context(ctx.Schema, entry, ResolvedTarget.Shared, null, ctx).SourceLocale(part.Locale);
        if (target is null || sourceLocale is null || entry.Variant(sourceLocale) is not { } source)
        {
            return false;
        }
        var type = entry.Type;
        var baseFields = target.BaseFields;
        var sourceFields = source.CurrentFields;
        var result = (JsonObject)baseFields.DeepClone();
        var publishedTexts = MatchedLists.KeyedNodes(ctx.Schema, target.Schema, baseFields).Select(n => (JsonNode)n.DeepClone()).ToList();
        foreach (var field in type.Fields.Where(f => f.IsMatchedList(MatchedContext.Entry)))
        {
            var published = baseFields[field.Key] as JsonArray;
            var other = new JsonArray();
            foreach (var node in published ?? [])
            {
                other.Add(node?.DeepClone());
            }
            foreach (var node in publishedTexts)
            {
                other.Add(node.DeepClone());
            }
            result[field.Key] = MatchedLists.Carry(ctx.Schema, field, MatchedContext.Entry, other, sourceFields[field.Key] as JsonArray, other).List;
        }
        var matchedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in type.Fields.Where(f => f.IsMatchedList(MatchedContext.Entry)))
        {
            if (result[field.Key] is JsonArray list)
            {
                matchedKeys.UnionWith(MatchedLists.IndexItems(ctx.Schema, field, MatchedContext.Entry, list).Keys);
            }
        }
        foreach (var field in target.Schema.Fields)
        {
            if (field.IsMatchedList(MatchedContext.Entry))
            {
                continue;
            }
            if (result.TryGetPropertyValue(field.Key, out var value))
            {
                result[field.Key] = MatchedLists.PruneKeys(ctx.Schema, field, MatchedContext.Entry, value, matchedKeys.Contains);
            }
        }
        ComponentKeys.CheckUnique(ctx.Schema, target.Schema, result);
        var resultChanged = target.Schema.ChangedFields(result, baseFields);
        if (resultChanged.Count == 0)
        {
            return false;
        }
        // The old shared draft is thrown away, not merged; the aligned one keeps only the matched items.
        var cleared = target with { Draft = null };
        await DraftCompletion.SavePartAsync(ctx, ResolvedTarget.Shared, entry.CurrentParent, revision, new DraftCompletion.PartWrite(
            cleared, result, resultChanged, resultChanged)
        {
            RowFields = resultChanged,
            CarriedOnly = shared.CarriedOnly,
        }, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>Removes a part's draft from a changeset.</summary>
    public static async ValueTask DiscardInChangesetAsync(OperationContext ctx, Guid entryId, string locale, Guid changesetId, CancellationToken ct)
    {
        await EntryLimits.RequireAsync(ctx, entryId, changesetId, [EntryLimits.LocaleOf(locale)], ct).ConfigureAwait(false);
        await EditLeases.CheckWriteAsync(ctx, entryId, locale, changesetId, ct).ConfigureAwait(false);
        await ctx.Content.DeleteDraftAsync(entryId, locale, changesetId, ct).ConfigureAwait(false);
    }

    /// <summary>Removes an entry a changeset made (it exists nowhere else), with every part's draft in it.</summary>
    public static async ValueTask PurgeCreatedAsync(OperationContext ctx, Guid entryId, Guid changesetId, CancellationToken ct)
    {
        await EntryLimits.RequireAsync(ctx, entryId, changesetId, [null], ct).ConfigureAwait(false);
        await EditLeases.CheckWriteAsync(ctx, entryId, PartRow.Invariant, changesetId, ct).ConfigureAwait(false);
        await ctx.Content.PurgeUnpublishedEntryAsync(entryId, changesetId, ct).ConfigureAwait(false);
    }
}
