using Aronia.Operations.Changesets;
using Aronia.Problems;

namespace Aronia.Operations.Entries;

/// <summary>
/// Runs the checks of <see cref="PublishEntryHandler"/> over everything the shared drafts change, without its permissions, approval or
/// locks: what stops the writing, for someone who may not publish it.
/// </summary>
internal sealed class ValidateEntryHandler : IOperationHandler<ValidateEntry, EntryValidation>
{
    private const int MaxProblems = 100;

    public async ValueTask<EntryValidation> Handle(ValidateEntry op, OperationContext ctx, CancellationToken ct)
    {
        EntryLoader.RefuseVersion(op.Entry);
        var found = new List<ChangesetProblem>();
        List<LoadedEntry> entries = [await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct).ConfigureAwait(false)];
        List<Guid> with = [.. (op.With ?? []).Select(e => e.Id).Where(id => id != op.Entry.Id).Distinct()];
        if (with.Count > 0)
        {
            var others = await EntryLoader.LoadSharedAsync(ctx, with, ct, lockEntries: false).ConfigureAwait(false);
            entries.AddRange(with.Where(others.ContainsKey).Select(id => others[id]));
            found.AddRange(with.Where(id => !others.ContainsKey(id)).Select(id => new ChangesetProblem(id, EntryLoader.NoEntry(id).Problem)));
        }
        var plans = new List<EntryPlan>();
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            // The first entry's parts are chosen as its publish chooses them; the others keep all their pending parts.
            List<PartState> parts;
            List<PartState> skipped;
            if (i == 0)
            {
                parts = PublishEntryHandler.ChooseParts(op.Locales, op.Invariant, ctx, entry, out skipped);
            }
            else
            {
                (parts, skipped) = MatchedWrites.SplitForPublish(entry, entry.AllParts.Where(p => p.HasPending), ctx.Now);
            }
            foreach (var part in skipped)
            {
                ctx.Warn(MatchedWrites.SkippedLanguageWarning(part));
            }
            if (parts.Count > 0)
            {
                plans.Add(new EntryPlan(entry) { Publish = parts, SkippedCarried = skipped });
            }
        }
        if (plans.Count == 0 && found.Count == 0)
        {
            return new EntryValidation(true, null);
        }

        try
        {
            var outcomes = Publisher.Prepare(ctx, plans, null);
            var baseline = new FutureState(ctx);
            var state = baseline.Clone();
            await Publisher.ValidateAsync(ctx, state, outcomes, null, ct, found).ConfigureAwait(false);
            await Publishing.WarnReferencesNotLiveAsync(ctx, state, outcomes, ct).ConfigureAwait(false);
            await Publishing.WarnPicturesWithoutTextAsync(ctx, state, outcomes, ct).ConfigureAwait(false);
            if (found.Count == 0)
            {
                await ChangesetPublishing.GuardScheduledAsync(ctx, await ctx.Content.GetScheduledChangesetsAsync(ct).ConfigureAwait(false), state, baseline, ct).ConfigureAwait(false);
            }
        }
        catch (ProblemException ex) when (!Fail.IsBusy(ex))
        {
            found.Add(new ChangesetProblem(ex.Entry, ex.Problem));
        }
        return found.Count == 0
            ? new EntryValidation(true, null)
            : new EntryValidation(false, found[0].Problem) { Problems = [.. found.Take(MaxProblems)], ProblemCount = found.Count };
    }
}
