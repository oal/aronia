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
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct).ConfigureAwait(false);
        var (parts, skipped) = MatchedWrites.SplitForPublish(loaded, loaded.AllParts.Where(p => p.HasPending), ctx.Now);
        foreach (var part in skipped)
        {
            ctx.Warn(MatchedWrites.SkippedLanguageWarning(part));
        }
        if (parts.Count == 0)
        {
            return new EntryValidation(true, null);
        }

        var found = new List<ChangesetProblem>();
        try
        {
            var outcomes = Publisher.Prepare(ctx, [new EntryPlan(loaded) { Publish = parts, SkippedCarried = skipped }], null);
            var baseline = new FutureState(ctx);
            var state = baseline.Clone();
            await Publisher.ValidateAsync(ctx, state, outcomes, null, ct, found).ConfigureAwait(false);
            await Publishing.WarnReferencesNotLiveAsync(ctx, state, outcomes, ct).ConfigureAwait(false);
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
