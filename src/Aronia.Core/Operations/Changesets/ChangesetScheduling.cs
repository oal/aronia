using Aronia.Content;
using Aronia.Events;
using Aronia.Json;
using Aronia.Operations.Access;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Changesets;

/// <summary>
/// Scheduling, unscheduling and asking for a review of a changeset, shared by their operations and by
/// <c>changesets.updateScheduled</c> (docs/spec/03-content-model.md#scheduled-changesets-are-future-published-state).
/// Each step does its own writes and emits its events; the caller owns the transaction.
/// </summary>
internal static class ChangesetScheduling
{
    /// <summary>Unschedules a scheduled (or failed) changeset. With <paramref name="keepPublishAt"/> its time stays as the wish (updateScheduled moving to review).</summary>
    public static async ValueTask<ChangesetRow> UnscheduleAsync(OperationContext ctx, ChangesetRow changeset, CancellationToken ct,
        bool keepPublishAt = false, ChangesetPublishing.GuardNote? guardNote = null, bool checkLimits = true)
    {
        // Taking a publish off the schedule decides it as scheduling does: the actor may publish every entry in it (grant
        // limits; M21-B's verification).
        if (checkLimits)
        {
            await ChangesetPublishing.RequireLimitsAsync(ctx, changeset, ct).ConfigureAwait(false);
        }
        if (changeset.State == ChangesetStates.Scheduled)
        {
            // Taking it out of the future published state mustn't break a later scheduled changeset that relies on it.
            var (state, later) = await ChangesetPublishing.StateBeforeAsync(ctx, (changeset.PublishAt!.Value, changeset.Id), changeset.Id, ct).ConfigureAwait(false);
            var (withChangeset, _) = await ChangesetPublishing.SimulateAsync(ctx, changeset, state, ct).ConfigureAwait(false);
            await ChangesetPublishing.GuardScheduledAsync(ctx, later, state, withChangeset ?? state, ct, note: guardNote).ConfigureAwait(false);
        }
        // Back to approved when an approval of its content still counts (scheduling didn't use it up), else open.
        var reopened = await ChangesetReviews.IsApprovedAsync(ctx, changeset, await ChangesetRules.ContentHashAsync(ctx, changeset.Id, ct).ConfigureAwait(false), ct).ConfigureAwait(false)
            ? ChangesetStates.Approved : ChangesetStates.Open;
        var open = ChangesetRules.Touch(ctx, changeset) with
        {
            State = reopened,
            PublishAt = keepPublishAt ? changeset.PublishAt : null,
            ScheduledBy = null,
            Failure = null,
            Attempts = 0,
            RetryAt = null,
        };
        await ctx.Content.UpdateChangesetAsync(open, ct).ConfigureAwait(false);
        ChangesetRules.EmitTransition(ctx, EventTypes.ChangesetUnscheduled, open);
        return open;
    }

    /// <summary>
    /// Checks what scheduling a changeset asks before its row changes, and returns its content hash: the content hash it may
    /// be bound to, the approval gate (unless <paramref name="checkApproval"/> leaves it to the caller), grant limits, and
    /// validation against the future published state at <paramref name="publishAt"/> and of later scheduled changesets.
    /// </summary>
    public static async ValueTask<string> ValidateScheduleAsync(OperationContext ctx, ChangesetRow changeset, DateTimeOffset publishAt, string? expectedHash, CancellationToken ct,
        bool checkApproval = true, FutureState? guardBaseline = null, bool guardLater = true, bool checkLimits = true)
    {
        string hash;
        if (checkApproval)
        {
            // Scheduling is publishing later: it needs the approval publishing would (and it is checked again when due).
            hash = (await PublishFinalization.CheckApprovalAsync(ctx, changeset, expectedHash, ct).ConfigureAwait(false)).ContentHash;
        }
        else
        {
            hash = await ChangesetRules.CheckContentHashAsync(ctx, changeset, expectedHash, ct).ConfigureAwait(false);
        }
        if (checkLimits)
        {
            await ChangesetPublishing.RequireLimitsAsync(ctx, changeset, ct, scheduling: true).ConfigureAwait(false);
        }

        // Validated against the future published state at publishAt: every scheduled changeset due before it applied.
        var (state, later) = await ChangesetPublishing.StateBeforeAsync(ctx, (publishAt, changeset.Id), changeset.Id, ct).ConfigureAwait(false);
        var endTimesChanged = await ChangesetPublishing.CheckScheduleAsync(ctx, changeset, publishAt, state, ct).ConfigureAwait(false);
        var (withChangeset, problem) = await ChangesetPublishing.SimulateAsync(ctx, changeset, state, ct, deciding: true, at: publishAt).ConfigureAwait(false);
        if (problem is not null)
        {
            throw new ProblemException(problem);
        }
        // And it mustn't break a changeset scheduled after it. When updating a scheduled changeset that stays scheduled,
        // the baseline is the timeline with its old content, so a later changeset that depends on it is no obstacle.
        if (guardLater)
        {
            await ChangesetPublishing.GuardScheduledAsync(ctx, later, withChangeset!, guardBaseline ?? state, ct, endTimesChanged: endTimesChanged).ConfigureAwait(false);
        }
        return hash;
    }

    /// <summary>Marks a validated changeset scheduled at <paramref name="publishAt"/>, emits <c>changeset.scheduled</c> and returns its view and warnings.</summary>
    public static async ValueTask<ChangesetScheduleResult> ApplyScheduleAsync(OperationContext ctx, ChangesetRow changeset, DateTimeOffset publishAt, string hash, CancellationToken ct)
    {
        // Scheduling is publishing later, without anyone there: the confirmation policy treats it as a publish.
        ctx.ChangedPublishedState = true;
        var scheduled = ChangesetRules.Touch(ctx, changeset) with
        {
            State = ChangesetStates.Scheduled,
            PublishAt = publishAt,
            ScheduledBy = ctx.Actor,
            ContentHash = hash,
            Failure = null,
            Attempts = 0,
            RetryAt = null,
        };
        await ctx.Content.UpdateChangesetAsync(scheduled, ct).ConfigureAwait(false);
        ChangesetRules.EmitTransition(ctx, EventTypes.ChangesetScheduled, scheduled);
        var view = await ChangesetViews.BuildAsync(ctx, scheduled, ct).ConfigureAwait(false);
        var warnings = new List<WriteWarning>();
        if (view.Entries.Count == 0)
        {
            // Allowed, as publishing an empty changeset is, but probably not what was meant.
            warnings.Add(new WriteWarning("nothingToPublish", null, "The changeset has no changes, so publishing it when due will change nothing. Unschedule it to add some."));
        }
        if (await RolesLapseByAsync(ctx, publishAt, ct).ConfigureAwait(false) is { } lapse)
        {
            warnings.Add(lapse);
        }
        return new ChangesetScheduleResult { Changeset = view, Warnings = warnings };
    }

    /// <summary>
    /// A warning when the right to publish it rests on roles from an identity provider that won't count any more when it is due
    /// (docs/spec/09-security.md#mapped-roles-and-connections), unless the scheduler signs in there again before: then it would fail.
    /// </summary>
    private static async ValueTask<WriteWarning?> RolesLapseByAsync(OperationContext ctx, DateTimeOffset publishAt, CancellationToken ct)
    {
        if (ctx.Actor.Kind != ActorKind.User || ctx.Access.MappedRolesMaxAge is null)
        {
            return null;
        }
        var then = await AccessGrants.LoadInSessionAsync(ctx.Session.Identity, ctx.Access, ctx.Actor.Id, publishAt, ctx.Actor.SessionId, ct).ConfigureAwait(false);
        bool Publishes(GrantedRole grant) => AccessRules.Allows(AccessRules.EffectiveSomewhere([grant], ctx.Access.AllRoles, ctx.Actor.Scopes), Permissions.ContentPublish);
        // A role that still counts then covers a lapsed one's when it has no limits, or the same.
        var lapsed = then.Lapsed.Where(l => Publishes(l.Grant)).ToList();
        if (lapsed.FirstOrDefault(l => !then.Grants.Any(g => (g.Limits.IsEmpty || g.Limits == l.Grant.Limits) && Publishes(g))) is not { } gone)
        {
            return null;
        }
        var provider = ctx.Access.ProviderLabel(gone.Provider);
        if (!ctx.Access.GivesRole(gone.Provider, gone.Grant.Role))
        {
            return new WriteWarning("providerRemoved", null, $"Your right to publish comes from the identity provider '{provider}', which doesn't give that role here any more, and won't count when this is due. " +
                "Have someone whose role was given in Aronia schedule it: otherwise it fails when due, and its drafts are kept.");
        }
        return new WriteWarning("providerRolesLapse", null, $"Your right to publish comes from {provider}, and counts for scheduled work only for a time after you sign in there. " +
            $"Sign in through {provider} again shortly before it is due, or have someone whose role was given in Aronia schedule it: otherwise it fails when due, and its drafts are kept.");
    }

    /// <summary>
    /// Asks for a review of an open changeset, as <c>changesets.requestReview</c> does: validates it, checkpoints each draft
    /// (reason review), moves it to <c>in_review</c> and records the request.
    /// </summary>
    public static async ValueTask<ChangesetRow> RequestReviewAsync(OperationContext ctx, ChangesetRow changeset, string? comment, CancellationToken ct, bool validate = true)
    {
        // Validation runs before review (docs/spec/03-content-model.md#changeset-lifecycle): a reviewer sees what would publish.
        // updateScheduled has already validated the updated content at its scheduled time.
        if (validate)
        {
            await ChangesetPublishing.ValidateNowAsync(ctx, changeset, lockEntries: false, ct).ConfigureAwait(false);
        }

        // The review checkpoints: each draft as the reviewer will see it, through the same function as a save.
        var drafts = await ctx.Content.GetChangesetDraftsAsync(changeset.Id, ct).ConfigureAwait(false);
        var entries = drafts.Select(d => d.EntryId).Distinct().Order().ToList();
        await ctx.Content.LockEntriesAsync(entries, ct).ConfigureAwait(false);
        foreach (var id in entries)
        {
            var loaded = await EntryLoader.LoadAsync(ctx, new EntryRef(id), lockEntry: false, ct, includeDeleted: true, layer: changeset.Id).ConfigureAwait(false);
            foreach (var part in loaded.AllParts.Where(p => p.Draft is not null && p.Layer == changeset.Id))
            {
                var version = await Checkpoints.WriteAsync(ctx, part, CheckpointReasons.Review, comment is { } c ? c[..Math.Min(c.Length, 500)] : null, loaded.CurrentParent,
                    ctx.Actor.ToRef(), ctx.Now, ct).ConfigureAwait(false);
                ctx.Emit(EventTypes.EntryCheckpointSaved, id, changeset.Id,
                    new CheckpointSavedPayload(part.IsInvariant ? null : part.Locale, version.Id, version.Number, version.Reason!, version.Note), AroniaJson.Context.CheckpointSavedPayload);
            }
        }

        var hash = await ChangesetRules.ContentHashAsync(ctx, changeset.Id, ct).ConfigureAwait(false);
        var reviewing = ChangesetRules.Touch(ctx, changeset) with { State = ChangesetStates.InReview };
        await ctx.Content.UpdateChangesetAsync(reviewing, ct).ConfigureAwait(false);
        await ctx.Content.InsertReviewAsync(new ChangesetReviewRow(ctx.NewId(), changeset.Id, ChangesetReviews.Requested, hash, ctx.Actor, null, comment, ctx.Now), ct).ConfigureAwait(false);
        ctx.Emit(EventTypes.ChangesetReviewRequested, null, changeset.Id, new ChangesetReviewPayload(changeset.Title, hash, null, comment) { Kind = changeset.Kind, Owner = changeset.Owner },
            AroniaJson.Context.ChangesetReviewPayload);
        return reviewing;
    }
}
