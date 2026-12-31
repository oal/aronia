using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Events;
using Aronia.Json;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// Sets an entry's own visibility (docs/spec/09-security.md#visibility-m20, ADR 0032), drafted like a move: recorded as a
/// <c>visibility</c> change in a changeset (applied when it publishes), or in the shared draft applied now, through the
/// publishing pipeline for a live entry (which recomputes its subtree's effective visibility) and on the entry for one
/// that isn't live (it takes it when it publishes). The result lists the pages whose effective visibility changes;
/// widening needs the dry run's confirm token.
/// </summary>
internal sealed class SetVisibilityHandler : IOperationHandler<SetEntryVisibility, EntryWriteResult>
{
    public async ValueTask<EntryWriteResult> Handle(SetEntryVisibility op, OperationContext ctx, CancellationToken ct)
    {
        var rule = ctx.Schema.ParseVisibility(op.Visibility, "/visibility");
        if (ChangeRecording.Recorded(ctx, op.Changeset, op.Target))
        {
            return await RecordAsync(ctx, op, rule, ct).ConfigureAwait(false);
        }
        await ctx.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: true, ct).ConfigureAwait(false);
        var locale = EntryLoader.ResolveLocale(ctx, loaded.Entry, loaded.Type, null);
        if (loaded.Visibility == rule.Encoded)
        {
            return Unchanged(ctx, await EntryLoader.BuildViewAsync(ctx, loaded, locale, ct).ConfigureAwait(false), null);
        }
        // Grant limits: content.write and content.visibility where the entry is (ADR 0033).
        await EntryLimits.RequireAsync(ctx, loaded, EntryLimits.All(loaded), ct).ConfigureAwait(false);
        var info = await AffectedAsync(ctx, loaded, rule, ct).ConfigureAwait(false);
        if (loaded.AllParts.Any(p => p.Published is not null))
        {
            // Applies now, through publishing: the documents, the subtree's effective visibility, events and cache tags.
            await Publisher.RunAsync(ctx, [new EntryPlan(loaded) { Visibility = rule.Encoded }], ct).ConfigureAwait(false);
        }
        else
        {
            // Not live: it takes the visibility when it publishes. The draft documents show it now, and those of the pages drafted below it.
            var below = (await ctx.Content.GetDraftedChildrenAsync([loaded.Entry.Id], ct).ConfigureAwait(false)).Where(id => id != loaded.Entry.Id).ToList();
            await ctx.Content.LockEntriesAsync(below, ct).ConfigureAwait(false);
            await ctx.Content.SetEntryVisibilityAsync(loaded.Entry.Id, rule.Encoded, ct).ConfigureAwait(false);
            ctx.Emit(EventTypes.EntryVisibilityChanged, loaded.Entry.Id, null,
                new EntryVisibilityChangedPayload(loaded.Entry.Type, loaded.Entry.SiteId, rule.ToNames(), VisibilityRule.Parse(loaded.Entry.EffectiveVisibility).Requirements,
                    loaded.WasEverLive ? VisibilityRule.Parse(loaded.Entry.EffectiveVisibility).Requirements : null),
                AroniaJson.Context.EntryVisibilityChangedPayload);
            await DraftProjection.RefreshAsync(ctx, [loaded.Entry.Id, .. below], ct).ConfigureAwait(false);
            ctx.RecordSharedStateChange(loaded.Entry.Id);
        }
        Confirm(ctx, info, live: Publishing.LiveKeys(ctx.Schema, loaded).Count > 0);
        var after = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct).ConfigureAwait(false);
        return Unpublishing.Result(ctx, await EntryLoader.BuildViewAsync(ctx, after, locale, ct).ConfigureAwait(false), unchanged: false) with { Visibility = info };
    }

    /// <summary>Records the change in a changeset (replacing an earlier one there), to apply when it publishes.</summary>
    private static async ValueTask<EntryWriteResult> RecordAsync(OperationContext ctx, SetEntryVisibility op, VisibilityRule rule, CancellationToken ct)
    {
        var resolved = await WriteTargets.ResolveAsync(ctx, op.Changeset, op.Target, ct, entry: op.Entry.Id).ConfigureAwait(false);
        var changeset = resolved.Changeset ?? throw new InvalidOperationException("A recorded visibility change needs a changeset.");
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct, layer: changeset.Id).ConfigureAwait(false);
        var locale = EntryLoader.ResolveLocale(ctx, loaded.Entry, loaded.Type, null);
        if (loaded.Visibility == rule.Encoded)
        {
            return Unchanged(ctx, await EntryLoader.BuildViewAsync(ctx, loaded, locale, ct).ConfigureAwait(false), WriteTarget.For(changeset));
        }
        // Grant limits: the entry where the changeset has it.
        await EntryLimits.RequireAsync(ctx, loaded, EntryLimits.All(loaded), ct).ConfigureAwait(false);
        var info = await AffectedAsync(ctx, loaded, rule, ct).ConfigureAwait(false);
        await ctx.Content.DeleteChangesAsync(changeset.Id, loaded.Entry.Id, ChangeKinds.Visibility, ct).ConfigureAwait(false);
        if (rule.Encoded != loaded.Entry.Visibility)
        {
            // Setting it back to what the entry has outside the changeset only takes the change out.
            await ctx.Content.InsertChangeAsync(new ChangeRow(changeset.Id, loaded.Entry.Id, null, ChangeKinds.Visibility,
                new JsonObject { ["visibility"] = rule.Encoded }, ctx.Now, ctx.Actor.ToRef()), ct).ConfigureAwait(false);
        }
        ctx.Emit(EventTypes.ChangesetChangeAdded, loaded.Entry.Id, changeset.Id, new ChangesetChangePayload(loaded.Entry.Id, ChangeKinds.Visibility, null),
            AroniaJson.Context.ChangesetChangePayload);
        var after = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct, layer: changeset.Id).ConfigureAwait(false);
        await DraftProjection.ProjectLayerAsync(ctx, after, await ctx.Content.GetEntryChangesAsync(after.Entry.Id, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        Confirm(ctx, info, live: false);
        return Unpublishing.Result(ctx, await EntryLoader.BuildViewAsync(ctx, after, locale, ct).ConfigureAwait(false), unchanged: false,
            target: WriteTarget.For(changeset)) with { Visibility = info };
    }

    private static EntryWriteResult Unchanged(OperationContext ctx, EntryView view, WriteTarget? target) =>
        Unpublishing.Result(ctx, view, unchanged: true, [new WriteWarning("nothingToChange", null, "The entry already has that visibility.")], target);

    /// <summary>Widening (anyone gaining access) needs the dry run's confirm token; narrowing never does.</summary>
    private static void Confirm(OperationContext ctx, VisibilityInfo info, bool live)
    {
        if (!info.Widens)
        {
            return;
        }
        var pages = info.Count == 1 ? "1 page" : $"{info.Count} pages";
        ctx.RequireConfirmation(NeedsConfirmationReason.ConfirmTokenRequired, "Making content more public needs confirming",
            live
                ? $"The change lets more readers read {pages} on the live site now."
                : $"The change lets more readers read {pages} once it publishes.",
            OperationContext.ConfirmHint(ctx.Operation, ctx.Actor,
                "Run entries.setVisibility with dryRun=true, review its 'visibility.pages', then repeat the call with its confirmToken (Aronia-Confirm-Token)."));
    }

    /// <summary>
    /// The pages whose effective visibility the change changes: the entry (as its layer has it, under its parent's
    /// published effective visibility) and its placed subtree, each before and after. What the confirm token binds to.
    /// </summary>
    internal static ValueTask<VisibilityInfo> AffectedAsync(OperationContext ctx, LoadedEntry loaded, VisibilityRule rule, CancellationToken ct) =>
        Visibilities.AffectedAsync(ctx, loaded, loaded.Visibility, loaded.CurrentParent, rule, loaded.CurrentParent, ct);
}
