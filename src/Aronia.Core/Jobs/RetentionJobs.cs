using System.Text.Json.Nodes;

namespace Aronia.Jobs;

/// <summary>How long the platform keeps what it may forget (<c>Aronia:Retention</c>; docs/spec/05-storage.md#retention-and-maintenance).</summary>
public sealed class RetentionOptions
{
    /// <summary>Events of the <c>draft</c> retention class (default 90 days, matching draft checkpoints).</summary>
    public TimeSpan DraftEvents { get; set; } = TimeSpan.FromDays(90);

    /// <summary>Finished webhook deliveries (default 30 days).</summary>
    public TimeSpan WebhookDeliveries { get; set; } = TimeSpan.FromDays(30);

    /// <summary>Finished job runs (default 30 days).</summary>
    public TimeSpan JobRuns { get; set; } = TimeSpan.FromDays(30);

    /// <summary>Finished runs of long operations, with the plan each was given (default 30 days): <c>runs.prune</c> removes older ones.</summary>
    public TimeSpan Runs { get; set; } = TimeSpan.FromDays(30);

    /// <summary>
    /// Draft checkpoints (default 90 days): <c>versions.prune</c> removes older ones, except the last checkpoint before
    /// each publish (a published version's parent).
    /// </summary>
    public TimeSpan DraftCheckpoints { get; set; } = TimeSpan.FromDays(90);
}

/// <summary>
/// <c>versions.prune</c> (destructive, daily): removes draft checkpoints older than <see cref="RetentionOptions.DraftCheckpoints"/>,
/// in batches, except the ones a published version names as its parent (the last checkpoint before each publish) and a
/// part's newest version. Published versions are kept forever. Destructive because what it removes can't be restored.
/// </summary>
public sealed class VersionPruneJob(RetentionOptions options) : IJob
{
    private const int Batch = 500;

    public static JobDefinition Definition => new("versions.prune", "15 3 * * *")
    {
        Destructive = true,
        Description = "Remove draft checkpoints past their retention (90 days by default), keeping the last checkpoint before each publish.",
        Timeout = TimeSpan.FromMinutes(30),
    };

    public async Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        var before = context.Clock.GetUtcNow() - options.DraftCheckpoints;
        var removed = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            int pruned;
            int found;
            await using (var session = await context.Storage.BeginAsync(cancellationToken).ConfigureAwait(false))
            {
                // Two statements: lock the candidates, then delete those still prunable on a fresh snapshot (a single
                // DELETE would check "no published version names it" on its start snapshot, missing a publish that
                // committed while it waited).
                var candidates = await session.Content.LockPrunableCheckpointsAsync(before, Batch, cancellationToken).ConfigureAwait(false);
                found = candidates.Count;
                pruned = await session.Content.DeleteCheckpointsAsync(candidates, cancellationToken).ConfigureAwait(false);
                await session.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            removed += pruned;
            await context.HeartbeatAsync(cancellationToken).ConfigureAwait(false);
            if (found < Batch)
            {
                break;
            }
        }
        return new JsonObject { ["checkpoints"] = removed };
    }
}

/// <summary>
/// <c>runs.prune</c> (destructive, daily): removes runs of long operations (a plan applied in chunks) that finished longer ago than
/// <see cref="RetentionOptions.Runs"/>, with their input, which is the plan's whole content. Destructive because a failed or cancelled run is
/// what the same plan resumes from: once it is gone, the plan starts afresh. What the run wrote stays.
/// </summary>
public sealed class RunPruneJob(RetentionOptions options) : IJob
{
    public static JobDefinition Definition => new("runs.prune", "20 3 * * *")
    {
        Destructive = true,
        Description = "Remove finished runs of long operations past their retention (30 days by default), with the plans they were given.",
    };

    public async Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        await using var session = await context.Storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        var removed = await session.Operations.PruneRunsAsync(context.Clock.GetUtcNow() - options.Runs, cancellationToken).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new JsonObject { ["runs"] = removed };
    }
}

/// <summary>
/// <c>retention.expired</c>: removes expired idempotency keys and confirm tokens (kept 24 hours and minutes; useless once
/// expired), every five minutes. Not destructive: nothing it removes can be used any more. Before removing OAuth access
/// tokens it voids the approvals given with revoked ones, and a revoked token's row stays while stored work names it.
/// </summary>
public sealed class ExpiredKeysJob : IJob
{
    public static JobDefinition Definition => new("retention.expired", "5m")
    {
        Description = "Remove expired idempotency keys, confirm tokens, sign-in leftovers and lapsed edit leases.",
        Timeout = TimeSpan.FromMinutes(2),
    };

    public async Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        await using var session = await context.Storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        var now = context.Clock.GetUtcNow();
        // Approvals given with a revoked token are voided before any token row goes (one a revoke raced with included).
        await Operations.Changesets.ChangesetReviews.VoidRevokedAsync(session, Operations.Actor.System, now, cancellationToken).ConfigureAwait(false);
        var pruned = await session.Operations.PruneExpiredAsync(now, cancellationToken).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new JsonObject { ["pruned"] = pruned };
    }
}

/// <summary>
/// <c>retention.prune</c>: applies the retention table daily: <c>draft</c>-class events after 90 days, finished webhook
/// deliveries and job runs after 30, and redirects from route history once they expire (3 years). Declared non-destructive:
/// it removes only what the retention policy says is no longer kept, never content or the audit trail.
/// </summary>
public sealed class RetentionJob(RetentionOptions options) : IJob
{
    public static JobDefinition Definition => new("retention.prune", "30 3 * * *")
    {
        Description = "Apply the retention table: draft-class events, webhook deliveries, job runs and expired history redirects.",
    };

    public async Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        var now = context.Clock.GetUtcNow();
        await using var session = await context.Storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        var events = await session.Platform.PruneDraftEventsAsync(now - options.DraftEvents, cancellationToken).ConfigureAwait(false);
        var deliveries = await session.Platform.PruneDeliveriesAsync(now - options.WebhookDeliveries, cancellationToken).ConfigureAwait(false);
        var runs = await session.Platform.PruneJobRunsAsync(now - options.JobRuns, cancellationToken).ConfigureAwait(false);
        var redirects = await session.Platform.PruneExpiredRedirectsAsync(now, cancellationToken).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new JsonObject { ["draftEvents"] = events, ["webhookDeliveries"] = deliveries, ["jobRuns"] = runs, ["redirects"] = redirects };
    }
}

/// <summary>
/// <c>previews.pruneOverlays</c>: removes stored version overlays (M24-B, ADR 0037) daily: one built for a model that is no longer
/// the one read by that no live preview token names, and one no token was made for in <c>Aronia:Preview:OverlayRetention</c> (7 days;
/// never less than the 24 hours a preview token lives).
/// Not destructive: an overlay is derived from versions, which it never touches, and the next token builds it again; and it removes
/// none a live token reads (a token lives at most a day, and one whose overlay was built for another model is refused already).
/// </summary>
public sealed class VersionOverlayPruneJob(IServiceProvider services, Schema.SchemaRegistry registry) : IJob
{
    public static JobDefinition Definition => new("previews.pruneOverlays", "45 3 * * *")
    {
        Description = "Remove stored version overlays (published changesets compared on their pages) no preview token needs any more.",
    };

    public async Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        var now = context.Clock.GetUtcNow();
        var options = (Query.PreviewOptions?)services.GetService(typeof(Query.PreviewOptions)) ?? new Query.PreviewOptions();
        await using var session = await context.Storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        var removed = await session.Content.PruneVersionOverlaysAsync(registry.View.ReadSchema.Hash, now - options.OverlayRetentionUsed, now, cancellationToken).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new JsonObject { ["overlays"] = removed };
    }
}
