using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Aronia.Events;
using Aronia.Json;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Operations.Runs;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Plans;

/// <summary>How plans apply (<c>Aronia:Plans</c>).</summary>
public sealed class PlanOptions
{
    /// <summary>
    /// Plans with more steps than this apply in chunks as a run, not in one transaction, and can't be dry-run: their
    /// unpublished changeset is the reviewable result (ADR 0020). Default 500.
    /// </summary>
    public int DryRunStepLimit { get; set; } = 500;

    /// <summary>Steps per transaction when a plan applies as a run. Default 100.</summary>
    public int ChunkSize { get; set; } = 100;

    /// <summary>
    /// The most steps <c>plans.check</c> accepts in one plan (docs/spec/08-agents.md#plans): a read-only check still has
    /// to hold the plan and its problems in memory. Default 50,000.
    /// </summary>
    public int CheckStepLimit { get; set; } = 50_000;

    /// <summary>How many unfinished runs (waiting or running) one actor may have; another is refused (<c>tooManyRuns</c>). Default 5.</summary>
    public int MaxUnfinishedRuns { get; set; } = 5;
}

/// <summary>
/// Large plans and content migrations as resumable runs (ADR 0020): the steps go into the plan's changeset in chunks,
/// a transaction each, with the run's checkpoint written in the same transaction; the publish (when the plan asks for
/// it) is the atomic step at the end. Applying the same plan again after a failure or a cancel resumes its run; a
/// corrected plan replaces the untouched changeset of a failed or cancelled run of the same actor
/// (<see cref="FailedRunChangesets"/>), and a failed run that wrote nothing removes the changeset it made.
/// </summary>
internal static class PlanRuns
{
    public const string ApplyOperation = "plans.apply";

    /// <summary>
    /// The warning on the dry run of a publishing plan over the dry-run limit: it applied nothing (so its <c>steps</c> are
    /// empty) and only returns the confirm token. The way to check such a plan first is its unpublished changeset.
    /// </summary>
    internal static Content.WriteWarning NotDryRun(int steps, int limit, string? migration) =>
        new("notDryRun", null,
            (migration is null ? $"The plan has {steps} steps" : $"The content migration '{migration}' has {steps} steps") +
            $", more than the dry-run limit ({limit}), so it applies in chunks and can't be dry-run: this dry run applied nothing and only returns the confirm token. " +
            (migration is null
                ? "To check it first, run aronia apply --check (plans.check: no transaction or dry-run limit (the host's check step cap applies)); then apply it with publish: false and validate its changeset (changesets.validate, or cs validate in the CLI), then publish the changeset."
                : "To check it first, apply the equivalent plan with aronia apply --check (plans.check: no transaction or dry-run limit (the host's check step cap applies)), or run it with publish: false and validate its changeset (changesets.validate, or cs validate in the CLI), then publish the changeset."))
        {
            Count = steps,
        };

    public static async ValueTask<PlanApplyResult> StartAsync(OperationContext ctx, PlanDocument plan, string kind, string? migration, PlanOptions options, CancellationToken ct)
    {
        if (ctx.Actor.ConfinedTo is not null)
        {
            // The worker applies a run as its stored actor, which carries no confinement.
            throw Fail.Refused(RefusedReason.OutsideChangeset,
                $"The plan has {plan.Steps.Count} steps, so it would apply as a background run, and {ctx.Actor.Client ?? "this client"} writes only in its conversation's changeset.",
                $"Apply at most {options.DryRunStepLimit} steps at a time.");
        }
        if (plan.Version != 1)
        {
            throw Fail.Usage(UsageReason.BadInput, $"The plan has version {plan.Version}; this version of Aronia applies version 1.", "Write the plan in format version 1.");
        }
        var names = new PlanNames(plan);
        PlanExecutor.ValidatePublishedTimes(plan, names);
        PlanExecutor.ValidateParentOrder(ctx, plan, names);
        var planJson = JsonSerializer.SerializeToNode(plan, AroniaJson.Context.PlanDocument)!.ToJsonString();
        var planHash = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(kind + "\n" + migration + "\n" + planJson)));
        if (plan.Publish && ctx.ConfirmsPublishedChanges)
        {
            // The run publishes in the worker, where nobody can confirm: an agent confirms when the run starts. Its dry run
            // applies nothing (the plan is over the dry-run limit) and returns the confirm token, bound to the plan and to
            // what the changeset it publishes (or resumes) already holds.
            ctx.Observe("plan", planHash);
            if (await PublishingChangesetAsync(ctx, plan, planHash, ct).ConfigureAwait(false) is { } covered)
            {
                ctx.Observe($"changeset-content:{covered}", await ChangesetRules.ContentHashAsync(ctx, covered, ct).ConfigureAwait(false));
            }
            ctx.RequireConfirmation(NeedsConfirmationReason.ConfirmTokenRequired, "The run needs confirming",
                $"The plan publishes its {plan.Steps.Count} steps when its run finishes, and this client confirms changes to published content with the token from a dry run.",
                $"Run '{ctx.Operation.Name}' with dryRun=true (it starts nothing and returns a confirm token), then repeat the call with Aronia-Confirm-Token. Or apply it with publish: false and publish the changeset.");
            if (ctx.DryRun)
            {
                var dryAssets = PlanExecutor.AssetIndex.Build(plan);
                var dryTypes = await PlanExecutor.ResolveAssetTypesAsync(ctx, names, dryAssets, plan.Changeset?.Id, ct).ConfigureAwait(false);
                return new PlanApplyResult(null, [], false, true)
                {
                    Migration = migration,
                    Warnings = PlanExecutor.CapWarnings([NotDryRun(plan.Steps.Count, options.DryRunStepLimit, migration), .. PlanExecutor.AssetConflictWarnings(dryAssets, dryTypes, names, ctx.Schema)]),
                };
            }
        }
        if (ctx.DryRun)
        {
            throw Fail.Usage(UsageReason.NotSupported,
                $"The plan has {plan.Steps.Count} steps, more than the dry-run limit ({options.DryRunStepLimit}), so it applies in chunks and can't be dry-run.",
                "Check it first with aronia apply --check (plans.check: no transaction or dry-run limit (the host's check step cap applies)), or apply it with publish: false: its unpublished changeset is the reviewable result (diff, validate, preview), and publishing it is one step.");
        }

        // One start at a time for an actor, so the runs counted below are all there are.
        await ctx.Session.Operations.LockRunsOfAsync(ctx.Actor.Id, ct).ConfigureAwait(false);

        // The same plan applied again after its run failed or was cancelled resumes that run from its checkpoint.
        foreach (var earlier in await ctx.Session.Operations.FindRunsOfPlanAsync(ctx.Actor.Id, planHash, ct).ConfigureAwait(false))
        {
            var earlierId = Guid.Parse((string)earlier.Input["changeset"]!);
            var resumable = earlier.State is RunStates.Failed or RunStates.Cancelled;
            // Under its lock, so a run that ends meanwhile and would delete the changeset sees this one waiting, or has deleted it.
            var into = resumable ? await ctx.Content.LockChangesetAsync(earlierId, exclusive: false, ct).ConfigureAwait(false) : null;
            if (resumable && into is null)
            {
                // Another run deleted the changeset it had made: there is nothing to resume into, so the plan starts afresh.
                break;
            }
            // A run's actor doesn't always see its changeset: a plan can apply into a changeset someone else owns, and its
            // entries can change site by site since. A run or its result is handed over only when the actor sees it.
            await ChangesetAccess.RequireSeenAsync(ctx, earlierId, ct).ConfigureAwait(false);
            if (resumable)
            {
                if (into!.State != ChangesetStates.Open)
                {
                    // Published or abandoned since: the plan starts afresh too.
                    break;
                }
                await EnsureMayStartAsync(ctx, options, ct).ConfigureAwait(false);
                if (await ctx.Session.Operations.LockRunAsync(earlier.Id, ct).ConfigureAwait(false) is not { State: RunStates.Failed or RunStates.Cancelled } locked)
                {
                    continue;
                }
                var resumed = locked with
                {
                    // Its claims count afresh (GiveUpAsync). When it ended stays recorded, for its actor's turn (ClaimRunAsync).
                    Checkpoint = WithClaims((JsonObject)locked.Checkpoint.DeepClone(), locked.Attempts),
                    // Whoever resumes it is whose rights it goes on with, not the sign-in it stopped under.
                    Actor = ctx.Actor,
                    State = RunStates.Queued, CancelRequested = false, Problem = null, LeaseUntil = null, UpdatedAt = ctx.Now, FinishedAt = null,
                };
                await ctx.Session.Operations.UpdateRunAsync(resumed, ct).ConfigureAwait(false);
                return Accepted(resumed, migration);
            }
            return Accepted(earlier, migration);
        }
        await EnsureMayStartAsync(ctx, options, ct).ConfigureAwait(false);

        Guid changesetId;
        var createdHere = false;
        var existing = plan.Changeset?.Id is { } named
            ? await ctx.Content.LockChangesetAsync(named, exclusive: false, ct).ConfigureAwait(false)
            : null;
        if (existing is not null)
        {
            await ChangesetAccess.RequireSeenAsync(ctx, existing.Id, ct).ConfigureAwait(false);
            if (existing.State != ChangesetStates.Open)
            {
                throw ChangesetRules.NotOpen(existing, "Apply the plan into a new changeset (leave out changeset.id).");
            }
            changesetId = existing.Id;
        }
        else
        {
            var created = await ctx.StepAsync(new CreateChangesetHandler(), new CreateChangeset
            {
                Title = plan.Changeset?.Title ?? "Plan",
                Description = plan.Changeset?.Description,
                Kind = kind,
                Id = plan.Changeset?.Id,
            }, ct).ConfigureAwait(false);
            changesetId = created.Id;
            createdHere = true;
        }

        var run = new RunRow(ctx.NewId(), ApplyOperation, ctx.Actor, RunStates.Queued,
            new JsonObject
            {
                ["kind"] = kind, ["migration"] = migration, ["changeset"] = changesetId.ToString(), ["planHash"] = planHash,
                ["createdChangeset"] = createdHere,
            },
            new JsonObject { ["next"] = 0 },
            new JsonObject { ["done"] = 0, ["total"] = plan.Steps.Count },
            null, null, false, 0, null, ctx.Now, ctx.Now, null);
        await ctx.Session.Operations.InsertRunAsync(run, planJson, ct).ConfigureAwait(false);
        return Accepted(run, migration);
    }

    /// <summary>
    /// The open existing changeset a run started by this call publishes into: the changeset of a failed or cancelled run
    /// it resumes, or the one its plan names (as <see cref="StartAsync"/> picks it when it starts a run).
    /// </summary>
    private static async ValueTask<Guid?> PublishingChangesetAsync(OperationContext ctx, PlanDocument plan, string planHash, CancellationToken ct)
    {
        foreach (var earlier in await ctx.Session.Operations.FindRunsOfPlanAsync(ctx.Actor.Id, planHash, ct).ConfigureAwait(false))
        {
            if (earlier.State is not (RunStates.Failed or RunStates.Cancelled))
            {
                return null;
            }
            var id = Guid.Parse((string)earlier.Input["changeset"]!);
            if (await ctx.Content.GetChangesetAsync(id, ct).ConfigureAwait(false) is not { } into)
            {
                break;
            }
            await ChangesetAccess.RequireSeenAsync(ctx, id, ct).ConfigureAwait(false);
            if (into.State == ChangesetStates.Open)
            {
                return id;
            }
            break;
        }
        if (plan.Changeset?.Id is { } named && await ctx.Content.GetChangesetAsync(named, ct).ConfigureAwait(false) is { } existing)
        {
            await ChangesetAccess.RequireSeenAsync(ctx, named, ct).ConfigureAwait(false);
            if (existing.State == ChangesetStates.Open)
            {
                return existing.Id;
            }
        }
        return null;
    }

    /// <summary>
    /// Refuses another run when the actor has as many unfinished ones as one may have. The caller holds the lock of the actor's runs
    /// (<see cref="IOperationStore.LockRunsOfAsync"/>), so starts at the same moment are counted one after another.
    /// </summary>
    private static async ValueTask EnsureMayStartAsync(OperationContext ctx, PlanOptions options, CancellationToken ct)
    {
        var most = options.MaxUnfinishedRuns;
        if (await ctx.Session.Operations.CountUnfinishedRunsAsync(ctx.Actor.Id, ct).ConfigureAwait(false) is var unfinished && unfinished >= most)
        {
            throw Fail.Conflict(ConflictReason.TooManyRuns, $"You have {unfinished} unfinished runs, and one actor may have {most} at once (Aronia:Plans:MaxUnfinishedRuns).",
                "Wait until one of them ends (runs.list), or cancel one (runs.cancel), then apply the plan again.");
        }
    }

    private static PlanApplyResult Accepted(RunRow run, string? migration) =>
        new(Guid.Parse((string)run.Input["changeset"]!), [], false, false) { Run = RunView.From(run.Actor, run), Migration = migration };

    /// <summary>Whether the run made its changeset itself, rather than applying into one that existed before; kept in its input for a worker resuming it.</summary>
    private static bool MadeChangeset(RunRow run, PlanDocument plan) =>
        run.Input["createdChangeset"] is JsonValue value && value.TryGetValue<bool>(out var made) ? made : plan.Changeset?.Id is null;

    /// <summary>The keyless create entries earlier chunks made, kept in the run's checkpoint so a resumed run doesn't report them.</summary>
    private static List<Guid> KeylessIn(JsonObject checkpoint) =>
        [.. (checkpoint["keyless"] as JsonArray ?? []).Select(id => Guid.Parse((string)id!))];

    /// <summary>
    /// How many times a run is claimed without getting a chunk (or its end) committed before it fails. A worker that dies says
    /// nothing, so a chunk that ends its worker is only seen by this: without it, the run would do the same to the next one.
    /// </summary>
    internal const int MaxClaimsWithoutProgress = 5;

    /// <summary>The checkpoint with the run's claims so far, from which those without progress are counted.</summary>
    private static JsonObject WithClaims(JsonObject checkpoint, int attempts)
    {
        checkpoint["claims"] = attempts;
        return checkpoint;
    }

    /// <summary>Fails a run that <see cref="MaxClaimsWithoutProgress"/> workers took up since its last checkpoint and none got any further with.</summary>
    public static async Task<bool> GiveUpAsync(OperationExecutor executor, RunRow run, TimeProvider clock, CancellationToken ct)
    {
        // One asked to stop ends as cancelled.
        if (run.CancelRequested || run.Attempts - ((int?)run.Checkpoint["claims"] ?? 0) <= MaxClaimsWithoutProgress)
        {
            return false;
        }
        await FailAsync(executor, run, TreeCycles.ToStored(Fail.Unavailable(UnavailableReason.RunInterrupted,
            $"The run was taken up {MaxClaimsWithoutProgress} times without finishing its next steps: its worker stopped, or lost the database, each time.",
            "See the host's log for why it stopped (it may have run out of memory). Applying the plan again resumes the run where it stopped.").Problem), clock, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Applies a plan run's remaining chunks, then publishes when the plan asks; the run's row records every step. Each
    /// transaction checks the run still belongs to this worker (it is still running, and no other worker has claimed it
    /// since: <c>attempts</c> is the fencing token) and writes its checkpoint with a fenced update that never touches
    /// <c>cancel_requested</c>, so a cancel is never overwritten, and a worker whose lease ran out rolls its chunk back
    /// instead of writing beside the one that took the run over. (The run row isn't locked up front: a row lock would
    /// assign the transaction its id before the entry locks the chunk takes, ADR 0022.)
    /// </summary>
    public static async Task ContinueAsync(OperationExecutor executor, RunRow run, PlanOptions options, TimeProvider clock, CancellationToken ct)
    {
        var plan = await PlanOfAsync(executor, run, ct).ConfigureAwait(false);
        // What is worked out from the whole plan (its ids by key, its create steps, its repeated $asset values) is worked out once, not for every chunk.
        var names = new PlanNames(plan);
        var assets = PlanExecutor.AssetIndex.Build(plan);
        var changesetId = Guid.Parse((string)run.Input["changeset"]!);
        var createdHere = MadeChangeset(run, plan);
        var migration = (string?)run.Input["migration"];
        var operation = executor.Catalog.Find(ApplyOperation)!;
        var chunk = Math.Max(1, options.ChunkSize);
        // What every transaction authorizes again with the actor's rights as they are then (a plan that publishes needs
        // content.publish): the run's input, as the call that started it.
        var input = new ApplyPlan { Plan = plan };
        // Problems and warnings name who acts, and the run keeps them longer than it keeps a deleted user: they name nobody.
        var actor = run.Actor.Kind == ActorKind.User ? run.Actor with { Name = "whoever started the run" } : run.Actor;
        var current = run;
        var warnings = new List<Content.WriteWarning>();
        try
        {
            // A corrected plan over the untouched changeset of a failed or cancelled run of the same actor replaces that
            // changeset: its entries are locked and it is abandoned before any chunk runs. Candidates are found in a
            // read-only session first, so a run with nothing to replace takes no write turn before its first chunk.
            // SaveAsync fences a worker that lost its lease so the replacement rolls back.
            var stopped = false;
            var createdIds = PlanExecutor.CreateIds(plan, key => names.IdOf(key));
            IReadOnlyList<Guid> candidates;
            await using (var read = await executor.Storage.BeginReadAsync(ct).ConfigureAwait(false))
            {
                var now = clock.GetUtcNow();
                now = now.AddTicks(-(now.Ticks % 10));
                candidates = await FailedRunChangesets.FindAsync(read, run.Actor, now, createdIds, changesetId, ct).ConfigureAwait(false);
            }
            if (candidates.Count > 0)
            {
                await executor.RunInTransactionAsync(operation, actor, input, async (ctx, token) =>
                {
                    if (await OwnedAsync(ctx, run, token).ConfigureAwait(false) is not { } row)
                    {
                        stopped = true;
                        return;
                    }
                    if (row.CancelRequested)
                    {
                        current = row with { State = RunStates.Cancelled, LeaseUntil = null, UpdatedAt = ctx.Now, FinishedAt = ctx.Now };
                        await SaveAsync(ctx, current, run, token).ConfigureAwait(false);
                        stopped = true;
                        return;
                    }
                    if (await FailedRunChangesets.LockAsync(ctx, candidates, token).ConfigureAwait(false) is { Count: > 0 } replacements)
                    {
                        await ctx.Content.LockEntriesAsync([.. replacements.SelectMany(r => r.Entries).Distinct().Order()], token).ConfigureAwait(false);
                        foreach (var replacement in replacements)
                        {
                            await FailedRunChangesets.RemoveAsync(ctx, replacement, token).ConfigureAwait(false);
                        }
                        await SaveAsync(ctx, row, run, token).ConfigureAwait(false);
                    }
                }, ct).ConfigureAwait(false);
                if (stopped)
                {
                    return;
                }
            }
            while ((int)current.Checkpoint["next"]! < plan.Steps.Count)
            {
                var stop = false;
                List<Content.WriteWarning> chunkWarnings = [];
                await executor.RunInTransactionAsync(operation, actor, input, async (ctx, token) =>
                {
                    if (await OwnedAsync(ctx, run, token).ConfigureAwait(false) is not { } row)
                    {
                        stop = true;
                        return;
                    }
                    if (row.CancelRequested)
                    {
                        current = row with { State = RunStates.Cancelled, LeaseUntil = null, UpdatedAt = ctx.Now, FinishedAt = ctx.Now };
                        await SaveAsync(ctx, current, run, token).ConfigureAwait(false);
                        stop = true;
                        return;
                    }
                    var next = (int)row.Checkpoint["next"]!;
                    // The run writes its changeset whatever has happened to the changeset's entries since it started.
                    ctx.SeenChangesets.Add(changesetId);
                    (var results, var warned) = await PlanExecutor.ApplyStepsAsync(ctx, plan, names, assets, changesetId, next, chunk, token).ConfigureAwait(false);
                    chunkWarnings = [.. warned];   // set, not added: the transaction can start over
                    var progress = (JsonObject)row.Progress.DeepClone();
                    progress["done"] = next + results.Count;
                    foreach (var outcome in results.GroupBy(r => r.Outcome))
                    {
                        progress[outcome.Key] = ((int?)progress[outcome.Key] ?? 0) + outcome.Count();
                    }
                    // The checkpoint commits with the chunk's writes: a crash resumes after the last committed chunk.
                    var keyless = KeylessIn(row.Checkpoint);
                    keyless.AddRange(results.Where(r => PlanExecutor.IsKeylessCreate(plan.Steps[r.Index])).Select(r => r.Entry));
                    var checkpoint = WithClaims(new JsonObject { ["next"] = next + results.Count }, run.Attempts);
                    if (keyless.Count > 0)
                    {
                        checkpoint["keyless"] = new JsonArray([.. keyless.Distinct().Order().Select(id => (JsonNode)id.ToString())]);
                    }
                    current = row with
                    {
                        Checkpoint = checkpoint,
                        Progress = progress,
                        UpdatedAt = ctx.Now,
                        // From now, not ctx.Now: the chunk may have waited and worked for longer than a lease since it began.
                        LeaseUntil = ctx.Clock.GetUtcNow() + RunProcessor.Lease,
                    };
                    await SaveAsync(ctx, current, run, token).ConfigureAwait(false);
                }, ct).ConfigureAwait(false);
                if (stop)
                {
                    return;
                }
                warnings.AddRange(chunkWarnings);
            }

            await executor.RunInTransactionAsync(operation, actor, input, async (ctx, token) =>
            {
                if (await OwnedAsync(ctx, run, token).ConfigureAwait(false) is not { } row)
                {
                    return;
                }
                if (row.CancelRequested)
                {
                    current = row with { State = RunStates.Cancelled, LeaseUntil = null, UpdatedAt = ctx.Now, FinishedAt = ctx.Now };
                    await SaveAsync(ctx, current, run, token).ConfigureAwait(false);
                    return;
                }
                ctx.SeenChangesets.Add(changesetId);
                if (plan.Publish)
                {
                    // The final publish takes the publish lock first, as every publish does (ADR 0022).
                    await ctx.Content.AcquirePublishLockAsync(token).ConfigureAwait(false);
                }
                // What the changeset holds is read under its lock: someone may have written to it while the run worked.
                var changeset = await ChangesetRules.LockAsync(ctx, changesetId, exclusive: true, token).ConfigureAwait(false);
                var changes = await ctx.Content.GetChangesAsync(changesetId, token).ConfigureAwait(false);
                var hasContent = (await ctx.Content.GetChangesetDraftsAsync(changesetId, token).ConfigureAwait(false)).Count > 0 || changes.Count > 0;
                var resultWarnings = new List<Content.WriteWarning>(warnings);
                if (await PlanExecutor.UnnamedEntriesAsync(ctx, plan, changesetId, KeylessIn(row.Checkpoint), changes, plan.Publish && hasContent, token).ConfigureAwait(false) is { } unnamed)
                {
                    resultWarnings.Add(unnamed);
                }
                var published = false;
                var assetTypes = await PlanExecutor.ResolveAssetTypesAsync(ctx, names, assets, changesetId, token).ConfigureAwait(false);
                resultWarnings.AddRange(PlanExecutor.AssetConflictWarnings(assets, assetTypes, names, ctx.Schema));
                if (plan.Publish && hasContent)
                {
                    // The atomic step: everything the run wrote goes live in one transaction, or nothing does.
                    await ctx.StepAsync(new PublishChangesetHandler(), new PublishChangeset { Changeset = changesetId }, token).ConfigureAwait(false);
                    resultWarnings.AddRange(ctx.Warnings.Where(w => w.Code == "refNotLive"));
                    published = true;
                }
                if (migration is not null && hasContent)
                {
                    await ctx.Session.Schema.RecordContentMigrationAsync(migration, changesetId, ctx.Now, ctx.Actor.ToRef(), token).ConfigureAwait(false);
                }
                var deleting = await DeleteIfUntouchedAsync(ctx, run, changesetId, createdHere, token).ConfigureAwait(false);
                var ended = changeset.State is ChangesetStates.Published or ChangesetStates.Abandoned;
                var result = new PlanApplyResult(deleting || (!hasContent && ended) ? null : changesetId, [], published, false)
                {
                    Migration = migration,
                    Warnings = PlanExecutor.CapWarnings(resultWarnings),
                };
                current = row with
                {
                    State = RunStates.Succeeded,
                    Result = JsonSerializer.SerializeToNode(result, AroniaJson.Context.PlanApplyResult),
                    LeaseUntil = null,
                    UpdatedAt = ctx.Now,
                    FinishedAt = ctx.Now,
                };
                await SaveAsync(ctx, current, run, token).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }
        catch (RunLostException)
        {
            // Another worker took the run over (this one's lease ran out), or it ended: this worker's chunk rolled back.
        }
        catch (ProblemException ex) when (executor.Storage.IsBusy(ex))
        {
            // A wait ran out outside a chunk's own retries: the run stays running, and the next worker takes it up.
        }
        catch (ProblemException) when (!executor.AcceptsWork)
        {
            // Another host applied a model this one can't write beside: the run goes on from its last checkpoint on a host that has
            // it, once the lease runs out.
        }
        catch (ProblemException ex)
        {
            // A changeset the run made with nothing in it goes with the failure, so a refused run leaves none behind.
            // What committed chunks wrote stays, never published; applying the plan again resumes.
            var problem = TreeCycles.ToStored(ex.Problem);
            try
            {
                await executor.RunInTransactionAsync(operation, actor, input, async (ctx, token) =>
                {
                    if (await OwnedAsync(ctx, run, token).ConfigureAwait(false) is not { } row)
                    {
                        return;
                    }
                    await DeleteIfUntouchedAsync(ctx, run, changesetId, createdHere, token).ConfigureAwait(false);
                    var now = ctx.Now;
                    await SaveAsync(ctx, row with { State = RunStates.Failed, Problem = problem, LeaseUntil = null, UpdatedAt = now, FinishedAt = now }, run, token)
                        .ConfigureAwait(false);
                }, ct).ConfigureAwait(false);
            }
            catch (ProblemException)
            {
                // The failure can't be recorded through the executor (its actor was disabled or its token revoked, or a
                // lock wait ran out, say): record it plainly. Its changeset stays, so applying the plan again resumes it.
                await FailAsync(executor, run, problem, clock, ct).ConfigureAwait(false);
            }
            catch (RunLostException)
            {
                // Another worker took the run over meanwhile: its transaction decides what becomes of it and its changeset.
            }
        }
    }

    /// <summary>
    /// The locked changeset, marked abandoned, when the run made it and nobody has touched it: still open, at version 1,
    /// with no drafts or changes, no live lease, no saved version and no other unfinished run naming it. Null otherwise.
    /// </summary>
    private static async ValueTask<ChangesetRow?> AbandonedIfUntouchedAsync(IStorageSession session, DateTimeOffset now, RunRow run, ChangesetRow changeset,
        Guid changesetId, bool createdHere, CancellationToken ct)
    {
        var hasContent = (await session.Content.GetChangesetDraftsAsync(changesetId, ct).ConfigureAwait(false)).Count > 0
            || (await session.Content.GetChangesAsync(changesetId, ct).ConfigureAwait(false)).Count > 0;
        var deleting = !hasContent && createdHere && changeset.State == ChangesetStates.Open && changeset.Version == 1
            && !await session.Content.AnyLeaseInChangesetAsync(changesetId, now, ct).ConfigureAwait(false)
            && !await session.Content.AnyVersionOfChangesetAsync(changesetId, ct).ConfigureAwait(false)
            && !await session.Operations.HasOtherUnfinishedRunWithChangesetAsync(run.Id, changesetId, ct).ConfigureAwait(false);
        return deleting
            ? changeset with { State = ChangesetStates.Abandoned, PublishAt = null, Version = changeset.Version + 1, UpdatedAt = now }
            : null;
    }

    /// <summary>
    /// Deletes the changeset the run made if nobody has touched it, emitting <c>changeset.abandoned</c>. Returns whether
    /// it was deleted.
    /// </summary>
    private static async ValueTask<bool> DeleteIfUntouchedAsync(OperationContext ctx, RunRow run, Guid changesetId, bool createdHere, CancellationToken ct)
    {
        var changeset = await ChangesetRules.LockAsync(ctx, changesetId, exclusive: true, ct).ConfigureAwait(false);
        if (await AbandonedIfUntouchedAsync(ctx.Session, ctx.Now, run, changeset, changesetId, createdHere, ct).ConfigureAwait(false) is not { } abandoned)
        {
            return false;
        }
        // Nothing drifted: the changeset the run made goes, as in a plan applied in one transaction.
        // Its readers learn it is gone from the event, as one abandoned in place.
        ChangesetRules.EmitTransition(ctx, EventTypes.ChangesetAbandoned, abandoned);
        await ctx.Content.DeleteChangesetAsync(changesetId, ct).ConfigureAwait(false);
        return true;
    }

    private static async Task<PlanDocument> PlanOfAsync(OperationExecutor executor, RunRow run, CancellationToken ct)
    {
        await using var session = await executor.Storage.BeginAsync(ct).ConfigureAwait(false);
        var json = await session.Operations.GetRunPlanAsync(run.Id, ct).ConfigureAwait(false) ?? throw new InvalidOperationException($"The run '{run.Id}' has no plan.");
        return JsonSerializer.Deserialize(json, AroniaJson.Context.PlanDocument)!;
    }

    /// <summary>The run's row while it is still this worker's: running, and not claimed by another worker since.</summary>
    private static async ValueTask<RunRow?> OwnedAsync(OperationContext ctx, RunRow claimed, CancellationToken ct) =>
        await ctx.Session.Operations.GetRunAsync(claimed.Id, ct).ConfigureAwait(false) is { State: RunStates.Running } row && row.Attempts == claimed.Attempts
            ? row
            : null;

    /// <summary>The fenced write of the run's row; when the run isn't this worker's any more, the whole transaction rolls back.</summary>
    private static async ValueTask SaveAsync(OperationContext ctx, RunRow run, RunRow claimed, CancellationToken ct)
    {
        if (!await ctx.Session.Operations.UpdateOwnedRunAsync(run, claimed.Attempts, ct).ConfigureAwait(false))
        {
            throw new RunLostException();
        }
    }

    private sealed class RunLostException : Exception;

    /// <summary>Records a run as failed, unless another worker has taken it over (or it finished) meanwhile.</summary>
    public static async Task FailAsync(OperationExecutor executor, RunRow claimed, JsonObject problem, TimeProvider clock, CancellationToken ct)
    {
        await using var session = await executor.Storage.BeginAsync(ct).ConfigureAwait(false);
        if (await session.Operations.GetRunAsync(claimed.Id, ct).ConfigureAwait(false) is { } row)
        {
            var now = clock.GetUtcNow();
            await session.Operations.UpdateOwnedRunAsync(row with { State = RunStates.Failed, Problem = problem, LeaseUntil = null, UpdatedAt = now, FinishedAt = now },
                claimed.Attempts, ct).ConfigureAwait(false);
        }
        await session.CommitAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Works through pending runs (the <c>worker</c> role's loop, or a test calling <see cref="RunPendingAsync"/>): each
/// run is claimed with a lease (FOR UPDATE SKIP LOCKED), so many workers can share the queue, and a run whose worker
/// died is picked up again when its lease runs out, from its last checkpoint. While a worker works on a run, a heartbeat
/// extends the lease a third of the way through it (a long chunk or the final publish can outlast one lease), so the
/// lease can be short: a crashed worker's run is taken over within half a minute.
/// </summary>
public sealed partial class RunProcessor(OperationExecutor executor, PlanOptions options, TimeProvider clock, ILogger<RunProcessor> logger)
{
    /// <summary>How long a run's lease lasts after its claim, its last checkpoint or its last heartbeat before another worker may take it over.</summary>
    public static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    /// <summary>Runs every pending run to its end (or failure); returns how many it worked on.</summary>
    public async Task<int> RunPendingAsync(CancellationToken cancellationToken = default)
    {
        var count = 0;
        while (!cancellationToken.IsCancellationRequested && executor.AcceptsWork)
        {
            RunRow? run;
            await using (var session = await executor.Storage.BeginAsync(cancellationToken).ConfigureAwait(false))
            {
                run = await session.Operations.ClaimRunAsync(clock, Lease, cancellationToken).ConfigureAwait(false);
                await session.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            if (run is null)
            {
                return count;
            }
            count++;
            if (await PlanRuns.GiveUpAsync(executor, run, clock, cancellationToken).ConfigureAwait(false))
            {
                LogRunGivenUp(logger, run.Id, PlanRuns.MaxClaimsWithoutProgress);
                continue;
            }
            using var beating = new CancellationTokenSource();
            var beater = BeatAsync(run, beating.Token);
            try
            {
                switch (run.Operation)
                {
                    case PlanRuns.ApplyOperation:
                        await PlanRuns.ContinueAsync(executor, run, options, clock, cancellationToken).ConfigureAwait(false);
                        break;
                    default:
                        await PlanRuns.FailAsync(executor, run, new JsonObject { ["code"] = "internal", ["title"] = $"No worker runs '{run.Operation}'." }, clock, cancellationToken)
                            .ConfigureAwait(false);
                        break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException
                                       && (executor.Storage.IsTransient(ex) || executor.Storage.IsUnavailable(ex) || executor.Storage.IsBusy(ex) || !executor.AcceptsWork))
            {
                // The database went away under the chunk (a restart, a failover): its transaction rolled back, and the
                // run stays running (as it does when this host may no longer work on it) from its last checkpoint. Its lease runs out, and the next worker takes it over.
                LogRunInterrupted(logger, ex, run.Id);
                return count;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogRunFailed(logger, ex, run.Id);
                await PlanRuns.FailAsync(executor, run,
                    new JsonObject { ["code"] = "internal", ["title"] = "Something went wrong", ["detail"] = "An unexpected error stopped the run; applying the plan again resumes it." },
                    clock, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await beating.CancelAsync().ConfigureAwait(false);
                await beater.ConfigureAwait(false);
            }
        }
        return count;
    }

    /// <summary>
    /// Extends the run's lease every third of it while this worker works on the run. A failed beat (the database briefly
    /// out of reach) is logged and tried again on the next one; a lost lease (another worker took the run over) stops the
    /// beats, and the fenced checkpoint write rolls this worker's chunk back. The beats keep a fixed schedule (a periodic
    /// timer, not a delay after each write), so a beat that comes due while the previous one is still writing isn't lost.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A failed heartbeat is logged and retried; it never faults the run.")]
    private async Task BeatAsync(RunRow run, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(Lease / 3, clock);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    await using var session = await executor.Storage.BeginAsync(cancellationToken).ConfigureAwait(false);
                    var held = await session.Operations.HeartbeatRunAsync(run.Id, run.Attempts, clock, Lease, cancellationToken).ConfigureAwait(false);
                    await session.CommitAsync(cancellationToken).ConfigureAwait(false);
                    if (!held)
                    {
                        return;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LogHeartbeatFailed(logger, ex, run.Id);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The worker is done with the run (or stopping).
        }
    }

    /// <summary>
    /// Declared maintenance (docs/spec/05-storage.md#retention-and-maintenance), run by the worker loop: idempotency keys
    /// past their 24 hours and confirm tokens past their expiry are deleted. Not destructive: both are useless once expired.
    /// </summary>
    public async Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default)
    {
        await using var session = await executor.Storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        var pruned = await session.Operations.PruneExpiredAsync(clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        return pruned;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Run {Run}: a heartbeat failed; the run continues and beats again")]
    private static partial void LogHeartbeatFailed(ILogger logger, Exception exception, Guid run);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Run {Run} was interrupted by the database; it resumes from its last checkpoint when its lease runs out")]
    private static partial void LogRunInterrupted(ILogger logger, Exception exception, Guid run);

    [LoggerMessage(Level = LogLevel.Error, Message = "Run {Run} failed: {Claims} workers took it up and stopped before finishing its next steps")]
    private static partial void LogRunGivenUp(ILogger logger, Guid run, int claims);

    [LoggerMessage(Level = LogLevel.Error, Message = "Run {Run} failed unexpectedly")]
    private static partial void LogRunFailed(ILogger logger, Exception exception, Guid run);
}
