using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Changesets;

/// <summary>
/// Forking a part into a changeset (docs/spec/03-content-model.md#changesets-planned-and-reviewable-changes): its
/// changeset draft starts from the published version, or from the shared draft. A part that was never published forks
/// from the shared draft unless told otherwise, since there is no published version to start from.
/// </summary>
internal static class Forking
{
    public const string FromPublished = "published";
    public const string FromShared = "shared";

    /// <summary>
    /// The part with a new changeset draft (not saved yet). <paramref name="viewChanged"/> lists the fields whose value
    /// in the changeset's view changed (from the published version to the shared draft's), which take
    /// <paramref name="revision"/>. The fields in <paramref name="keep"/> stay as the changeset's view shows them, whatever
    /// the shared draft has: those a write into the changeset gives whole.
    /// </summary>
    public static PartState Fork(OperationContext ctx, PartState part, string? from, long revision, out IReadOnlyList<string> viewChanged, IReadOnlySet<string>? keep = null)
    {
        if (part.Layer is not { } changesetId || part.Draft is not null)
        {
            throw new InvalidOperationException("Only a part without a draft in a changeset layer can be forked.");
        }
        var source = from ?? (part.Published is not null ? FromPublished : FromShared);
        DraftRow draft;
        if (source == FromShared && part.SharedDraft is { } shared)
        {
            List<string> changed = [.. shared.ChangedFields.Where(f => keep?.Contains(f) != true)];
            var bases = (JsonObject)shared.Bases.DeepClone();
            foreach (var field in keep ?? Enumerable.Empty<string>())
            {
                bases.Remove(field);
            }
            if (part.Published is null && part.LastPublished is null && part.LiveBase is { } live)
            {
                foreach (var field in changed)
                {
                    if (bases[field] is null)
                    {
                        bases[field] = live.Id.ToString();
                    }
                }
            }
            draft = new DraftRow(part.Part.EntryId, part.Locale, changesetId, revision, (JsonObject)shared.Data.DeepClone(), shared.ParentId,
                changed, bases, Conflicts.OnlyChanged(shared.Conflicts, changed), ctx.Actor.ToRef(), ctx.Now)
            {
                // Sync writes the source's values as its own content, so its forks are not carried-only drafts.
                CarriedOnly = !ctx.MatchedCarryDisabled && shared.CarriedOnly,
            };
        }
        else
        {
            var data = (JsonObject?)part.Base?.Data.DeepClone() ?? part.Schema.CreateDefaults();
            draft = new DraftRow(part.Part.EntryId, part.Locale, changesetId, revision, data, part.Base?.ParentId, [], [], [], ctx.Actor.ToRef(), ctx.Now);
        }

        var before = part.CurrentFields;
        var forked = part with { Draft = draft };
        viewChanged = part.Schema.ChangedFields(forked.CurrentFields, before);
        var fieldRevisions = (JsonObject)part.Part.PublishedFieldRevisions.DeepClone();
        foreach (var field in viewChanged)
        {
            fieldRevisions[field] = revision;
        }
        return forked with
        {
            Draft = draft with { Revision = viewChanged.Count > 0 ? revision : part.Part.PublishedRevision, FieldRevisions = fieldRevisions },
        };
    }

    /// <summary>
    /// Saves a forked part's changeset draft as it is (changesets.addEntry), with its references. Adding a part to a
    /// changeset writes to it there, so the part's edit leases in the changeset are checked first.
    /// </summary>
    public static async ValueTask WriteForkAsync(OperationContext ctx, PartState forked, CancellationToken ct)
    {
        var draft = forked.Draft ?? throw new InvalidOperationException("The part has no forked draft.");
        // Grant limits: the entry where the changeset has it (ADR 0033).
        await EntryLimits.RequireAsync(ctx, draft.EntryId, draft.ChangesetId, [EntryLimits.LocaleOf(draft.Locale)], ct).ConfigureAwait(false);
        await EditLeases.CheckWriteAsync(ctx, draft.EntryId, draft.Locale, draft.ChangesetId, ct).ConfigureAwait(false);
        await ctx.Content.SaveDraftAsync(draft, ct).ConfigureAwait(false);
        await ctx.Content.ReplaceDraftReferencesAsync(draft.EntryId, draft.Locale, draft.ChangesetId,
            EntryWrites.DraftReferences(ctx.Schema, forked.Schema, draft.EntryId, draft.Locale, draft.ChangesetId, draft.Data, draft.ChangedFields), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Forks the parts of a changeset write that touch parts the changeset doesn't have yet. Refuses parts the changeset
    /// unpublishes or deletes: a part can't be both drafted and taken down in one changeset. The fields in
    /// <paramref name="keep"/> stay as the changeset's view shows them (<see cref="Fork"/>).
    /// </summary>
    public static LoadedEntry ForkForWrite(OperationContext ctx, LoadedEntry loaded, IEnumerable<PartState> parts, IReadOnlyList<ChangeRow> changes, long revision,
        IReadOnlySet<string>? keep = null)
    {
        var result = loaded;
        foreach (var part in parts)
        {
            EnsureNotTakenDown(part, changes);
            if (part.Draft is null)
            {
                result = result.WithPart(Fork(ctx, part, null, revision, out _, keep));
            }
        }
        return result;
    }

    /// <summary>Refuses a draft of a part the changeset unpublishes or deletes.</summary>
    public static void EnsureNotTakenDown(PartState part, IReadOnlyList<ChangeRow> changes)
    {
        var down = changes.FirstOrDefault(c => c.EntryId == part.Part.EntryId &&
            (c.Kind == ChangeKinds.Delete || (c.Kind == ChangeKinds.Unpublish && (c.Locale is null || c.Locale == part.Locale))));
        if (down is not null)
        {
            throw Fail.Usage(UsageReason.BadInput,
                $"The changeset {(down.Kind == ChangeKinds.Delete ? "deletes the entry" : $"unpublishes {(down.Locale is null ? "the entry" : $"its '{down.Locale}' variant")}")}, so it can't also draft it.",
                "Remove that change from the changeset (changesets.removeEntry), or use another changeset.");
        }
    }
}
