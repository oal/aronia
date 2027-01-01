using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Events;
using Aronia.Json;
using Aronia.Operations.Changesets;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// Completes a write that changes one or more parts: it takes the write's revision, updates or inserts each part's
/// row, saves each part's draft through <see cref="EntryWrites.SaveDraftAsync"/>, emits its draft events, carries a
/// matched list's change to the entry's other languages, projects the layer once, and returns the entry with its draft
/// summary.
/// </summary>
internal static class DraftCompletion
{
    /// <summary>One part a write saves: its state in the layer, the values to save, and the fields its draft and events record.</summary>
    /// <param name="Part">The part in the layer being written, after any fork that the handler already made.</param>
    /// <param name="View">The part's fields to save.</param>
    /// <param name="ViewChanged">The fields whose value in the layer's view changed; a changeset draft records their revision.</param>
    /// <param name="EventFields">The fields the part's <c>entry.draftSaved</c> event lists.</param>
    internal sealed record PartWrite(PartState Part, JsonObject View, IEnumerable<string> ViewChanged, IEnumerable<string> EventFields)
    {
        /// <summary>The fields whose revision the shared part row records. Every write sets it explicitly, because a changeset fork can change the view without this write changing those fields.</summary>
        public required IEnumerable<string> RowFields { get; init; }

        /// <summary>The fields this write changed from the view it started with, when that differs from <see cref="ViewChanged"/>: a new variant's view changes every variant field, while adding it with an empty list edits no list. Defaults to <see cref="ViewChanged"/>.</summary>
        public IEnumerable<string>? WrittenFields { get; init; }

        /// <summary>True when the layer has no row for the part yet; the completion inserts it.</summary>
        public bool InsertPart { get; init; }

        public bool CheckpointBeforeRemoval { get; init; }

        public JsonObject? CheckpointBefore { get; init; }

        /// <summary>Unknown top-level fields this write changes; null keeps the part's own changed unknown fields.</summary>
        public IReadOnlyList<string>? UnknownChanged { get; init; }

        /// <summary>The part as it stood before any fork into a changeset; a checkpoint is kept only if it had a draft.</summary>
        public PartState? CheckpointPart { get; init; }

        /// <summary>True when the draft exists only because a matched-list carry wrote it (publishing its language needs it live).</summary>
        public bool CarriedOnly { get; init; }

        /// <summary>True for a write that publishing makes to another language's draft, which asks no grant or lease of its own.</summary>
        public bool SkipAccessChecks { get; init; }

        /// <summary>The checkpoint a removal kept before this write, when one was made or found.</summary>
        public Action<VersionRow>? OnCheckpoint { get; init; }

        public VariantCreatedPayload? VariantCreated { get; init; }

        /// <summary>
        /// True when <c>entry.variantCreated</c> is emitted after the draft is saved and before <c>entry.draftSaved</c>
        /// (AddLocale); false emits it before the draft is saved (UpdateEntry creating a variant).
        /// </summary>
        public bool VariantCreatedAfterSave { get; init; }

        /// <summary>The base version ids to record for the changed fields, instead of the draft's or the part's (a discard takes another language's list and its base).</summary>
        public IReadOnlyDictionary<string, JsonNode?>? Bases { get; init; }
    }

    /// <summary>What the handler hands to the completion: the entry after its in-memory changes, the parts to write, and its carry plan.</summary>
    /// <param name="After">The entry after the handler's in-memory changes, before the completion saves its parts.</param>
    /// <param name="ParentId">The draft's tree parent, passed to <see cref="EntryWrites.SaveDraftAsync"/> and matched-list carry.</param>
    /// <param name="Parts">The parts to save, in the order the write touches them.</param>
    /// <param name="Carry">The matched-list carry plan to hand off after the parts are saved; null when the write does not carry.</param>
    /// <param name="DraftLocale">The locale whose drafted parts make the result's draft summary.</param>
    internal sealed record Plan(LoadedEntry After, Guid? ParentId, IReadOnlyList<PartWrite> Parts,
        MatchedWrites.CarryPlan? Carry = null, string? DraftLocale = null)
    {
        /// <summary>
        /// True when the result's draft summary describes only the last saved part, as AddLocale reports the new
        /// variant; false describes every drafted part read in <see cref="DraftLocale"/>.
        /// </summary>
        public bool SummaryFromLastSavedPart { get; init; }

        /// <summary>
        /// True when the projected entry's changes come from the plan's in-memory rows, as an UpdateEntry step of a
        /// plan reads them; false reads the stored entry changes.
        /// </summary>
        public bool ReadPlanChanges { get; init; }

        /// <summary>Where a carry of this plan keeps a checkpoint before removing texts: the language and the version.</summary>
        public Action<string, VersionRow>? OnCarryCheckpoint { get; init; }
    }

    internal sealed record Result(LoadedEntry Loaded, long Revision, DraftInfo? Draft, IReadOnlyList<OtherLocale> OtherLocales);

    public static async ValueTask<Result> CompleteAsync(OperationContext ctx, ResolvedTarget target, Guid entryId,
        Func<long, ValueTask<Plan>> planFor, CancellationToken ct, long? revision = null)
    {
        var rev = revision ?? await ctx.Content.NextRevisionAsync(entryId, ct).ConfigureAwait(false);
        var plan = await planFor(rev).ConfigureAwait(false);
        var after = plan.After;
        PartState? lastSaved = null;
        foreach (var write in plan.Parts)
        {
            var saved = await SavePartAsync(ctx, target, plan.ParentId, rev, write, ct).ConfigureAwait(false);
            after = after.WithPart(saved);
            lastSaved = saved;
        }

        IReadOnlyList<OtherLocale> otherLocales = [];
        if (plan.Carry is { HasWork: true } carry)
        {
            var carried = await carry.SaveAsync(ctx, after, target, rev, plan.ParentId, ct, plan.OnCarryCheckpoint).ConfigureAwait(false);
            after = carried.Loaded;
            otherLocales = [.. otherLocales, .. carried.OtherLocales];
        }

        var changes = plan.ReadPlanChanges && ctx.PlanEntries is { } rows
            ? await rows.ChangesAsync(ctx, entryId, ct).ConfigureAwait(false)
            : await ctx.Content.GetEntryChangesAsync(entryId, ct).ConfigureAwait(false);
        await DraftProjection.ProjectLayerAsync(ctx, after, changes, ct).ConfigureAwait(false);

        DraftInfo? draft;
        if (plan.SummaryFromLastSavedPart)
        {
            draft = lastSaved?.Draft is { } saved ? new DraftInfo(rev, saved.ChangedFields, []) : null;
        }
        else
        {
            var remaining = after.PartsFor(plan.DraftLocale).Where(p => p.Draft is not null).ToList();
            draft = remaining.Count == 0 ? null : DraftInfo(remaining, rev);
        }
        return new Result(after, rev, draft, otherLocales);
    }

    /// <summary>Saves one part's row and draft as the completion sequence does for each part, and returns the part with its draft.</summary>
    internal static async ValueTask<PartState> SavePartAsync(OperationContext ctx, ResolvedTarget target, Guid? parentId, long revision, PartWrite write, CancellationToken ct)
    {
        var part = write.Part;
        var entryId = part.Part.EntryId;
        if (target.Layer is null)
        {
            // The part keeps the shared view's field revisions even when its draft goes away, so a stale patch is
            // still checked against this change.
            var bumped = ViewRevisions.Bump(part.Part, write.RowFields, revision, ctx.Now);
            if (write.InsertPart)
            {
                await ctx.Content.InsertPartAsync(bumped, ct).ConfigureAwait(false);
            }
            else
            {
                await ctx.Content.UpdatePartAsync(bumped, ct).ConfigureAwait(false);
            }
            part = part with { Part = bumped };
        }
        else if (write.InsertPart)
        {
            await ctx.Content.InsertPartAsync(part.Part, ct).ConfigureAwait(false);
        }
        if (write.VariantCreated is { } created && !write.VariantCreatedAfterSave)
        {
            ctx.Emit(EventTypes.EntryVariantCreated, entryId, target.Layer, created, AroniaJson.Context.VariantCreatedPayload);
        }
        var draft = await EntryWrites.SaveDraftAsync(ctx, part, write.View, parentId, revision, ct, write.ViewChanged,
            autosave: true, checkpointBeforeRemoval: write.CheckpointBeforeRemoval, checkpointBefore: write.CheckpointBefore,
            unknownChanged: write.UnknownChanged, checkpointPart: write.CheckpointPart,
            carriedOnly: write.CarriedOnly, checkAccess: !write.SkipAccessChecks, onCheckpoint: write.OnCheckpoint,
            bases: write.Bases, writtenFields: write.WrittenFields ?? write.ViewChanged).ConfigureAwait(false);
        var saved = part with { Draft = draft };
        if (write.VariantCreated is { } later && write.VariantCreatedAfterSave)
        {
            ctx.Emit(EventTypes.EntryVariantCreated, entryId, target.Layer, later, AroniaJson.Context.VariantCreatedPayload);
        }
        EntryWrites.EmitDraftSaved(ctx, entryId, saved, revision, draft?.ChangedFields ?? [], write.EventFields);
        return saved;
    }

    /// <summary>The draft summary of a write: the changed fields and conflict markers of the parts read.</summary>
    internal static DraftInfo DraftInfo(IReadOnlyList<PartState> drafts, long revision)
    {
        var conflicts = new JsonArray();
        foreach (var part in drafts)
        {
            foreach (var marker in part.Draft!.Conflicts.OfType<JsonObject>())
            {
                var copy = (JsonObject)marker.DeepClone();
                copy["locale"] = part.IsInvariant ? null : part.Locale;
                conflicts.Add((JsonNode)copy);
            }
        }
        return new DraftInfo(revision, [.. drafts.SelectMany(d => d.Draft!.ChangedFields)], conflicts);
    }
}
