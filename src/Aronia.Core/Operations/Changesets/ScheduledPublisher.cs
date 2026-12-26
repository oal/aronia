using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Aronia.Events;
using Aronia.Json;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Changesets;

/// <summary>
/// Publishes scheduled changesets when they come due (docs/spec/03-content-model.md#scheduled-changesets-are-future-published-state).
/// Scheduling is state, not a job: this runs from the worker role's loop and is safe on many instances. Each due
/// changeset is claimed under the publish lock, validated again, and published as the actor who scheduled it, whose
/// rights are checked again. One that can't publish (a typed problem, or the database refusing the data) moves to
/// <c>failed</c> with the problem recorded, emits <c>changeset.failed</c>, and keeps its drafts. A deadlock or a
/// serialization failure leaves it scheduled for the next tick. Any other exception is a bug that may repeat: the
/// attempt is counted and the changeset waits (backing off) while the worker moves on to the next due changeset; after
/// <see cref="MaxAttempts"/> attempts it fails with the error recorded.
/// </summary>
public sealed partial class ScheduledPublisher(
    IStorage storage,
    IOperationPolicy policy,
    IChangesetPolicy changesetPolicy,
    SchemaRegistry registry,
    OperationCatalog catalog,
    TimeProvider clock,
    ILogger<ScheduledPublisher> logger,
    Access.AccessOptions access,
    IApprovalPolicy approvals,
    IServiceProvider services)
{
    /// <summary>Attempts that fail for a reason that isn't the changeset's before it fails.</summary>
    public const int MaxAttempts = 5;

    /// <summary>The wait before the next attempt after <paramref name="attempts"/> failed ones: 30 s, doubling, at most an hour.</summary>
    public static TimeSpan Backoff(int attempts) => TimeSpan.FromSeconds(Math.Min(3600, 30 * Math.Pow(2, Math.Max(0, attempts - 1))));

    /// <summary>Publishes every changeset due now. Returns how many it published, failed or put back to retry.</summary>
    public async Task<int> RunDueAsync(CancellationToken cancellationToken = default)
    {
        if (!registry.IsApplied)
        {
            return 0;
        }
        var handled = 0;
        while (!cancellationToken.IsCancellationRequested && registry.AcceptsWork && await RunOneAsync(cancellationToken).ConfigureAwait(false))
        {
            handled++;
        }
        return handled;
    }

    private async Task<bool> RunOneAsync(CancellationToken ct)
    {
        // A cheap check first, so an idle worker never takes the publish lock.
        await using (var probe = await storage.BeginReadAsync(ct).ConfigureAwait(false))
        {
            if (!await probe.Content.HasDueChangesetAsync(clock.GetUtcNow(), ct).ConfigureAwait(false))
            {
                return false;
            }
        }

        var descriptor = catalog.Get(typeof(PublishChangeset));
        Guid changesetId;
        string name;
        Problem? failure;
        await using (var session = await storage.BeginAsync(ct).ConfigureAwait(false))
        {
            // The publish lock first (ADR 0019), then the claim, so the lock order matches every other publish.
            ChangesetRow? changeset;
            try
            {
                await session.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
                changeset = await session.Content.ClaimDueChangesetAsync(clock.GetUtcNow(), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (storage.IsBusy(ex))
            {
                // Something else holds the publish lock or the changeset due first: it stays scheduled for the next tick.
                LogBusy(logger, ex.Message);
                await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                return false;
            }
            var view = registry.View;
            if (changeset is null || !view.AcceptsWork)
            {
                // Nothing is due, or it stays scheduled for a host on the newer model.
                await session.RollbackAsync(ct).ConfigureAwait(false);
                return false;
            }
            changesetId = changeset.Id;
            name = ChangesetNames.English(changeset);
            var input = new PublishChangeset { Changeset = changeset.Id };
            Actor? acting = null;
            try
            {
                // Never as the stored snapshot alone: the scheduler is checked again (deleted, disabled, a revoked token)
                // and their rights read again; one who can't act any more fails the changeset, keeping its drafts.
                var actor = await Access.StoredActors.RecheckAsync(session, access, changeset.ScheduledBy ?? Actor.System, clock.GetUtcNow(), ct).ConfigureAwait(false);
                acting = actor;
                failure = OperationExecutor.AgentRefusal(actor, descriptor) ?? await policy.AuthorizeAsync(actor, descriptor, input, ct).ConfigureAwait(false);
                if (failure is null)
                {
                    var context = new OperationContext(descriptor, actor, dryRun: false, clock, session, registry, changesetPolicy, services, confirmed: false, view)
                    {
                        Approvals = approvals, Access = access, Policy = policy, LimitPermissions = OperationContext.LimitPermissionsOf(descriptor, input),
                    };
                    await ChangesetPublishing.PublishAsync(context, changeset, null, ct).ConfigureAwait(false);
                    // Other changesets the publish rebased lose an approval of their old content.
                    await ChangesetReviews.FlushWritesAsync(context, ct).ConfigureAwait(false);
                    await session.Events.AppendAsync(context.Events, ct).ConfigureAwait(false);
                    await session.CommitAsync(ct).ConfigureAwait(false);
                    LogPublished(logger, changeset.Id, name);
                    return true;
                }
            }
            catch (ProblemException ex) when (!storage.IsBusy(ex))
            {
                failure = acting?.Explain(ex.Problem) ?? ex.Problem;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && storage.IsDataError(ex))
            {
                // A failure validation couldn't foresee, such as a database constraint: the changeset fails, keeping its drafts.
                failure = new Problem { Code = ProblemCode.Internal, Title = "The changeset couldn't be published", Detail = ex.Message };
            }
            catch (Exception ex) when (ex is not OperationCanceledException && (storage.IsTransient(ex) || storage.IsUnavailable(ex) || storage.IsBusy(ex)))
            {
                // A deadlock, a serialization failure, a wait that ran out or the database going away says nothing about the changeset: it stays
                // scheduled for the next tick, without counting an attempt.
                LogRetrying(logger, ex, changeset.Id, name);
                await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                return false;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Anything else is a bug that may happen every time. It must not block the changesets due after this one:
                // count the attempt, back off, and move on; after MaxAttempts the changeset fails with the error.
                await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                await RecordAttemptAsync(changesetId, descriptor, storage.IsOutOfLocks(ex) ? Fail.LockTableFull() : ex, ct).ConfigureAwait(false);
                return true;
            }
            await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }

        await RecordFailureAsync(changesetId, descriptor, failure, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>Counts a failed attempt, in a transaction of its own: the changeset waits for its backoff, or fails after <see cref="MaxAttempts"/>.</summary>
    private async Task RecordAttemptAsync(Guid changesetId, OperationDescriptor descriptor, Exception error, CancellationToken ct)
    {
        int attempts;
        await using (var session = await storage.BeginAsync(ct).ConfigureAwait(false))
        {
            await session.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
            var changeset = await session.Content.LockChangesetAsync(changesetId, exclusive: true, ct).ConfigureAwait(false);
            if (changeset is null || changeset.State != ChangesetStates.Scheduled)
            {
                await session.RollbackAsync(ct).ConfigureAwait(false);
                return;
            }
            attempts = changeset.Attempts + 1;
            LogAttemptFailed(logger, error, changeset.Id, ChangesetNames.English(changeset), attempts, MaxAttempts);
            if (attempts < MaxAttempts)
            {
                await session.Content.UpdateChangesetAsync(changeset with { Attempts = attempts, RetryAt = clock.GetUtcNow() + Backoff(attempts) }, ct).ConfigureAwait(false);
                await session.CommitAsync(ct).ConfigureAwait(false);
                return;
            }
            await session.RollbackAsync(ct).ConfigureAwait(false);
        }
        await RecordFailureAsync(changesetId, descriptor, new Problem
        {
            Code = ProblemCode.Internal,
            Title = "The changeset couldn't be published",
            Detail = $"Publishing failed {attempts} times with an unexpected error: {error.GetType().Name}: {error.Message}",
        }, ct).ConfigureAwait(false);
    }

    /// <summary>Moves a changeset that couldn't publish to <c>failed</c>, with the problem, in a transaction of its own.</summary>
    private async Task RecordFailureAsync(Guid changesetId, OperationDescriptor descriptor, Problem problem, CancellationToken ct)
    {
        await using var session = await storage.BeginAsync(ct).ConfigureAwait(false);
        await session.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
        var changeset = await session.Content.LockChangesetAsync(changesetId, exclusive: true, ct).ConfigureAwait(false);
        if (changeset is null || changeset.State != ChangesetStates.Scheduled)
        {
            await session.RollbackAsync(ct).ConfigureAwait(false);
            return;
        }
        var context = new OperationContext(descriptor, changeset.ScheduledBy ?? Actor.System, dryRun: false, clock, session, registry, changesetPolicy, services);
        var failed = ChangesetRules.Touch(context, changeset) with
        {
            State = ChangesetStates.Failed,
            Failure = Entries.TreeCycles.ToStored(problem),
            RetryAt = null,
        };
        await session.Content.UpdateChangesetAsync(failed, ct).ConfigureAwait(false);
        context.Emit(EventTypes.ChangesetFailed, null, changeset.Id,
            new ChangesetFailedPayload(changeset.Title, problem.Code.WireName(), problem.Reason)
            {
                Places = [.. problem.Errors.Select(e => new ChangesetFailedPlace(e.Pointer, e.Code, e.Entry, e.Locale)).Distinct().Take(ChangesetFailedPayload.MaxPlaces)],
                Kind = changeset.Kind,
                Owner = changeset.Owner,
            }, AroniaJson.Context.ChangesetFailedPayload);
        await session.Events.AppendAsync(context.Events, ct).ConfigureAwait(false);
        await session.CommitAsync(ct).ConfigureAwait(false);
        LogFailed(logger, changeset.Id, ChangesetNames.English(changeset), problem.Reason ?? problem.Code.WireName());
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "A due changeset waits for the next tick: {Error}")]
    private static partial void LogBusy(ILogger logger, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "Published scheduled changeset {Changeset} ({Name})")]
    private static partial void LogPublished(ILogger logger, Guid changeset, string name);

    [LoggerMessage(Level = LogLevel.Error, Message = "Publishing scheduled changeset {Changeset} ({Name}) failed for a reason that isn't the changeset's; trying again on the next tick")]
    private static partial void LogRetrying(ILogger logger, Exception exception, Guid changeset, string name);

    [LoggerMessage(Level = LogLevel.Error, Message = "Publishing scheduled changeset {Changeset} ({Name}) threw an unexpected error (attempt {Attempt} of {MaxAttempts})")]
    private static partial void LogAttemptFailed(ILogger logger, Exception exception, Guid changeset, string name, int attempt, int maxAttempts);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Scheduled changeset {Changeset} ({Name}) failed: {Reason}")]
    private static partial void LogFailed(ILogger logger, Guid changeset, string name, string reason);
}
