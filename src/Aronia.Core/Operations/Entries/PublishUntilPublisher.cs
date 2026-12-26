using Microsoft.Extensions.Logging;
using Aronia.Content;
using Aronia.Events;
using Aronia.Json;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// Takes entries down at their end time (docs/spec/03-content-model.md#publish-until): runs from the worker role's loop
/// beside <see cref="ScheduledPublisher"/>, as Aronia, under the publish lock, whoever set the time. No approval is needed
/// then. A refusal keeps the entry live and its time: the problem is recorded, <c>entry.publishUntilFailed</c> is emitted
/// once, and the worker tries again with the scheduled publisher's waits, up to an hour apart, for as long as the time
/// stands.
/// </summary>
public sealed partial class PublishUntilPublisher(
    IStorage storage,
    IOperationPolicy policy,
    IChangesetPolicy changesetPolicy,
    SchemaRegistry registry,
    OperationCatalog catalog,
    TimeProvider clock,
    ILogger<PublishUntilPublisher> logger,
    Access.AccessOptions access,
    IApprovalPolicy approvals,
    IServiceProvider services,
    HostInfo? host = null)
{
    /// <summary>Takes down every entry due at its end time now. Returns how many it took down or recorded a failed try for.</summary>
    public async Task<int> RunDueAsync(CancellationToken cancellationToken = default)
    {
        // A site-only host serves a site alone and writes nothing.
        if (host?.SiteOnly == true || !registry.IsApplied)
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
            if (!await probe.Content.HasDuePublishUntilAsync(clock.GetUtcNow(), ct).ConfigureAwait(false))
            {
                return false;
            }
        }

        var descriptor = catalog.Get(typeof(UnpublishEntry));
        Guid entryId;
        List<(string Locale, bool Published)> failedParts = [];
        Problem? failure;
        await using (var session = await storage.BeginAsync(ct).ConfigureAwait(false))
        {
            Guid? due;
            try
            {
                await session.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
                due = await session.Content.ClaimDuePublishUntilEntryAsync(clock.GetUtcNow(), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (storage.IsBusy(ex))
            {
                LogBusy(logger, ex.Message);
                await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                return false;
            }
            var view = registry.View;
            if (due is not { } id || !view.AcceptsWork)
            {
                await session.RollbackAsync(ct).ConfigureAwait(false);
                return false;
            }
            entryId = id;
            var context = new OperationContext(descriptor, Actor.System, dryRun: false, clock, session, registry, changesetPolicy, services, confirmed: false, view)
            {
                Approvals = approvals, Access = access, Policy = policy, LimitPermissions = OperationContext.LimitPermissionsOf(descriptor, null),
            };
            try
            {
                // Every entry lock before the first write (ADR 0022); the publish lock is held already.
                await session.Content.LockEntriesAsync([entryId], ct).ConfigureAwait(false);
                var loaded = await EntryLoader.LoadAsync(context, new EntryRef(entryId), lockEntry: false, ct).ConfigureAwait(false);
                var now = context.Now;
                static bool RetryDue(PartState part, DateTimeOffset now) =>
                    part.Part.PublishUntilFailure is null || part.Part.PublishUntilRetryAt is null || part.Part.PublishUntilRetryAt <= now;
                var invariantDue = loaded.Invariant.Published is not null && loaded.Invariant.Part.PublishUntil is { } whole && whole <= now && RetryDue(loaded.Invariant, now);
                var variants = loaded.Variants.Values.Where(p => p.Published is not null && p.Part.PublishUntil is { } at && at <= now && RetryDue(p, now)).ToList();
                if (!invariantDue && variants.Count == 0)
                {
                    await session.RollbackAsync(ct).ConfigureAwait(false);
                    return false;
                }
                var unpublish = invariantDue
                    ? [.. loaded.AllParts.Where(p => p.Published is not null)]
                    : variants;
                failedParts = [.. unpublish.Select(p => (p.Locale, true))];
                await Publisher.RunAsync(context, [new EntryPlan(loaded) { Unpublish = unpublish }], ct).ConfigureAwait(false);
                // Shared publishing state changed: approved changesets holding it lose their approval.
                await ChangesetReviews.FlushWritesAsync(context, ct).ConfigureAwait(false);
                await session.Events.AppendAsync(context.Events, ct).ConfigureAwait(false);
                await session.CommitAsync(ct).ConfigureAwait(false);
                LogTakenDown(logger, entryId);
                return true;
            }
            catch (ProblemException ex) when (!storage.IsBusy(ex))
            {
                failure = Actor.System.Explain(ex.Problem);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && storage.IsDataError(ex))
            {
                failure = new Problem { Code = ProblemCode.Internal, Title = "The entry couldn't be taken down at its end time", Detail = ex.Message };
            }
            catch (Exception ex) when (ex is not OperationCanceledException && (storage.IsTransient(ex) || storage.IsUnavailable(ex) || storage.IsBusy(ex)))
            {
                LogRetrying(logger, ex, entryId);
                await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                return false;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                failure = new Problem
                {
                    Code = ProblemCode.Internal,
                    Title = "The entry couldn't be taken down at its end time",
                    Detail = "An unexpected error stopped the worker.",
                };
                await RecordFailureAsync(entryId, failedParts, failure, ct).ConfigureAwait(false);
                return true;
            }
            await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }

        await RecordFailureAsync(entryId, failedParts, failure, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>Records the refusal on the parts that were due, emits the event once, and sets the next try's wait.</summary>
    private async Task RecordFailureAsync(Guid entryId, IReadOnlyList<(string Locale, bool Published)> parts, Problem problem, CancellationToken ct)
    {
        await using var session = await storage.BeginAsync(ct).ConfigureAwait(false);
        await session.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
        var row = await session.Content.LockEntryAsync(entryId, ct).ConfigureAwait(false);
        if (row is null)
        {
            await session.RollbackAsync(ct).ConfigureAwait(false);
            return;
        }
        var descriptor = catalog.Get(typeof(UnpublishEntry));
        var context = new OperationContext(descriptor, Actor.System, dryRun: false, clock, session, registry, changesetPolicy, services)
        {
            Approvals = approvals, Access = access, Policy = policy, LimitPermissions = OperationContext.LimitPermissionsOf(descriptor, null),
        };
        var loaded = await EntryLoader.LoadAsync(context, new EntryRef(entryId), lockEntry: false, ct, includeDeleted: true).ConfigureAwait(false);
        var stored = TreeCycles.ToStored(problem);
        var now = context.Now;
        var locales = new List<string?>();
        var first = false;
        foreach (var part in loaded.AllParts.Where(p => p.Published is not null && p.Part.PublishUntil is { } at && at <= now))
        {
            if (parts.Count > 0 && parts.All(p => p.Locale != part.Locale))
            {
                continue;
            }
            var attempts = part.Part.PublishUntilAttempts + 1;
            var updated = part.Part with
            {
                PublishUntilFailure = stored,
                PublishUntilAttempts = attempts,
                PublishUntilRetryAt = clock.GetUtcNow() + ScheduledPublisher.Backoff(attempts),
            };
            await session.Content.UpdatePartAsync(updated, ct).ConfigureAwait(false);
            locales.Add(part.IsInvariant ? null : part.Locale);
            first |= part.Part.PublishUntilFailure is null;
        }
        if (locales.Count == 0)
        {
            await session.RollbackAsync(ct).ConfigureAwait(false);
            return;
        }
        if (first)
        {
            context.Emit(EventTypes.EntryPublishUntilFailed, entryId, null,
                new EntryPublishUntilFailedPayload(row.Type, row.SiteId, locales, problem.Code.WireName(), problem.Reason),
                AroniaJson.Context.EntryPublishUntilFailedPayload, [$"e:{entryId}"]);
            await session.Events.AppendAsync(context.Events, ct).ConfigureAwait(false);
        }
        await session.CommitAsync(ct).ConfigureAwait(false);
        LogFailed(logger, entryId, problem.Reason ?? problem.Code.WireName());
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Publish until waits for the next tick: {Error}")]
    private static partial void LogBusy(ILogger logger, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "Took entry {entry} down at its end time")]
    private static partial void LogTakenDown(ILogger logger, Guid entry);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Taking entry {Entry} down at its end time failed: {Reason}")]
    private static partial void LogFailed(ILogger logger, Guid entry, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Taking entry {Entry} down at its end time failed for a reason that isn't its own; trying again with backoff")]
    private static partial void LogRetrying(ILogger logger, Exception exception, Guid entry);
}
