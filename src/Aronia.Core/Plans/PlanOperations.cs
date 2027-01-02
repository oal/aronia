using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Aronia.Content;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Plans;

[Operation("plans.apply", Effect = Effect.Write, Scope = Scopes.ContentWrite, LongRunning = true, MaxInputBytes = InputSizes.Bulk, MaxInputBytesSetting = "Aronia:Plans:MaxRequestBytes",
    Summary = "Apply a plan: write its steps (upserts by deterministic id) into one changeset, and publish it when the plan says so. Starting content declared on a type is not applied by plan steps: only entries.create applies it. A dry run is the real run, rolled back.")]
[HttpEndpoint("POST", "plans/apply")]
[OperationExample("Seed an author and an article", """{ "plan": { "version": 1, "namespace": "6f1c2a8e-0b7d-4e7a-9a3e-2c1f0d9b8a7c", "changeset": { "title": "Seed" }, "steps": [ { "create": "author", "key": "kari", "fields": { "name": "Kari Nordmann" } } ], "publish": false } }""")]
[OperationReasons(UsageReason.BadInput, UsageReason.NotSupported, UsageReason.TooComplex, UsageReason.UnknownType, UsageReason.BadRef, UsageReason.UnknownField, UsageReason.ReadOnlyField, UsageReason.BadPath, ValidationReason.FieldInvalid, ValidationReason.NotAllowedChild, ValidationReason.TreeCycle, ValidationReason.TreeTooDeep, ValidationReason.CrossSite, ConflictReason.EntryExists, ConflictReason.EntryInAnotherChangeset, ConflictReason.ChangesetNotOpen, ConflictReason.TooManyRuns, ConflictReason.RevisionMismatch, ConflictReason.FieldConflict, ConflictReason.RouteTaken, ConflictReason.NoRoomBetween, ConflictReason.SingletonExists, ValidationReason.AddressReserved, ValidationReason.PathTooLong, ValidationReason.RequiredMissing, ValidationReason.InvariantNotPublished, ValidationReason.RequiredRefNotLive, ValidationReason.TargetLanguageMissing, ValidationReason.ParentNotLive, ValidationReason.NotUnique, ValidationReason.BreaksScheduled, ValidationReason.EntryDeleted, ValidationReason.Referenced, ValidationReason.LiveChildren, ValidationReason.MountInUse, ValidationReason.MountNotLive, ValidationReason.Singleton, ValidationReason.ReferenceRestricted, ValidationReason.PublishUntilConflict, ValidationReason.PublishUntilPassed, ValidationReason.CheckFailed, NotFoundReason.Entry, NotFoundReason.Blob, NotFoundReason.Route, RefusedReason.MissingPermission, RefusedReason.ApprovalRequired, RefusedReason.DraftLeased)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ApplyPlan: IOperation<PlanApplyResult>, IRequiresPermissions, IValidatableOperation
{
    public required PlanDocument Plan { get; init; }

    /// <summary>
    /// A plan that publishes its changeset needs publish rights too, one whose steps set a visibility needs
    /// <c>content.visibility</c>, as <c>entries.setVisibility</c> does, and one whose steps give an original publish time
    /// <c>content.backdate</c>, as <c>entries.create</c> does.
    /// </summary>
    IEnumerable<string> IRequiresPermissions.RequiredPermissions =>
        [.. Plan.Publish ? [Operations.Access.Permissions.ContentPublish] : Array.Empty<string>(),
            .. Plan.Steps.Any(s => s.Visibility is not null) ? [Operations.Access.Permissions.ContentVisibility] : Array.Empty<string>(),
            .. Plan.Steps.Any(s => s.PublishedAt is not null) ? [Operations.Access.Permissions.ContentBackdate] : Array.Empty<string>()];

    private static readonly string[] TargetKeys = ["$key", "id"], ParentKeys = ["$key", "id", "path", "locale"];

    /// <summary>
    /// A step's targets are free JSON in the input's schema, so what they hold is checked here: a property a target doesn't
    /// take (a <c>locale</c> in <c>unpublish</c>, which goes beside it) would otherwise be left out.
    /// </summary>
    public IEnumerable<ProblemError> Validate()
    {
        // The changeset is made as a step of this operation, whose own input nothing validates (changesets.create refuses the same).
        if (Plan.Changeset is { } changeset && string.IsNullOrWhiteSpace(changeset.Title))
        {
            yield return new ProblemError("/plan/changeset/title", "badInput", "'title' can't be empty");
        }
        foreach (var (step, index) in Plan.Steps.Select((s, i) => (s, i)))
        {
            foreach (var (name, target) in new[]
            {
                ("set", step.Set), ("move", step.Move), ("delete", step.Delete), ("unpublish", step.Unpublish), ("parent", step.Parent), ("after", step.After), ("before", step.Before),
            })
            {
                var keys = name == "parent" ? ParentKeys : TargetKeys;
                foreach (var unknown in (target as JsonObject)?.Select(p => p.Key).Where(k => !keys.Contains(k, StringComparer.Ordinal)) ?? [])
                {
                    yield return new ProblemError($"/plan/steps/{index}/{name}/{InputBinding.Segment(unknown)}", "badInput",
                        $"'{InputBinding.Shorten(unknown)}' isn't a property of step {index}'s {name} (properties: {string.Join(", ", keys)})" +
                        (unknown == "locale" ? $"; locale goes beside {name}, in the step" : ""));
                }
                foreach (var error in WrongTypes(target, keys, $"/plan/steps/{index}/{name}", $"Step {index}'s {name}"))
                {
                    yield return error;
                }
            }
            // "$key", "$asset", "$markdown" and "$html" stand for a field's value, never for all of a step's fields.
            foreach (var directive in step.Fields?.Select(p => p.Key).Where(IsDirective) ?? [])
            {
                yield return new ProblemError($"/plan/steps/{index}/fields/{InputBinding.Segment(directive)}", "badInput",
                    $"'{InputBinding.Shorten(directive)}' isn't a field: step {index}'s fields are given by name, and a name starting with '$' goes in a field's value");
            }
        }
    }

    internal static bool IsDirective(string field) => field.StartsWith('$');

    /// <summary>A target is an id or an object, and what it names its entry by is a text. A <c>null</c> locale is one left out.</summary>
    private static IEnumerable<ProblemError> WrongTypes(JsonNode? target, string[] keys, string pointer, string named)
    {
        if (target is JsonObject o)
        {
            foreach (var key in keys)
            {
                if (o.TryGetPropertyValue(key, out var value) && !PlanExecutor.TryString(value, out _) && (value is not null || key != "locale"))
                {
                    yield return new ProblemError($"{pointer}/{key}", "badInput", $"{named} {key} must be string, not {InputBinding.KindOf(value)}");
                }
                else if (key == "path" && PlanExecutor.TryString(value, out var path) && path.Length == 0)
                {
                    yield return new ProblemError($"{pointer}/{key}", "badInput", $"{named} {key} can't be empty: the site's front page is '/'");
                }
            }
        }
        else if (target is not null && !PlanExecutor.TryString(target, out _))
        {
            yield return new ProblemError(pointer, "badInput", $"{named} must be string or object, not {InputBinding.KindOf(target)}");
        }
    }
}

[Operation("migrations.run", Effect = Effect.Write, Scope = Scopes.ContentWrite, LongRunning = true,
    Summary = "Run a registered content migration: its changes to every published entry of its type go into a migration changeset, published when asked. A migration that was applied before writes nothing.")]
[HttpEndpoint("POST", "migrations/{migration}/run")]
[OperationExample("Run a content migration into its changeset", """{ "migration": "2027-03-split-author-name" }""")]
[OperationReasons(NotFoundReason.Migration, UsageReason.BadInput, UsageReason.NotSupported, UsageReason.TooComplex, UsageReason.UnknownType, UsageReason.BadRef, UsageReason.UnknownField, UsageReason.ReadOnlyField, UsageReason.BadPath, ValidationReason.FieldInvalid, ValidationReason.NotAllowedChild, ValidationReason.TreeCycle, ValidationReason.TreeTooDeep, ValidationReason.CrossSite, ConflictReason.EntryExists, ConflictReason.EntryInAnotherChangeset, ConflictReason.ChangesetNotOpen, ConflictReason.TooManyRuns, ConflictReason.RevisionMismatch, ConflictReason.FieldConflict, ConflictReason.RouteTaken, ConflictReason.NoRoomBetween, ConflictReason.SingletonExists, ValidationReason.AddressReserved, ValidationReason.PathTooLong, ValidationReason.RequiredMissing, ValidationReason.InvariantNotPublished, ValidationReason.RequiredRefNotLive, ValidationReason.TargetLanguageMissing, ValidationReason.ParentNotLive, ValidationReason.NotUnique, ValidationReason.BreaksScheduled, ValidationReason.EntryDeleted, ValidationReason.Referenced, ValidationReason.LiveChildren, ValidationReason.MountInUse, ValidationReason.MountNotLive, ValidationReason.Singleton, ValidationReason.ReferenceRestricted, ValidationReason.PublishUntilConflict, ValidationReason.PublishUntilPassed, ValidationReason.CheckFailed, NotFoundReason.Entry, NotFoundReason.Blob, NotFoundReason.Route, RefusedReason.MissingPermission, RefusedReason.ApprovalRequired, RefusedReason.DraftLeased)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RunContentMigration : IOperation<PlanApplyResult>, IRequiresPermissions
{
    /// <summary>The migration's id (<c>2027-03-split-author-name</c>).</summary>
    public required string Migration { get; init; }

    /// <summary>Publish the migration changeset once it is written (the atomic step).</summary>
    public bool Publish { get; init; }

    IEnumerable<string> IRequiresPermissions.RequiredPermissions => Publish ? [Operations.Access.Permissions.ContentPublish] : [];
}

internal sealed class ApplyPlanHandler(PlanOptions options) : IOperationHandler<ApplyPlan, PlanApplyResult>
{
    public ValueTask<PlanApplyResult> Handle(ApplyPlan op, OperationContext ctx, CancellationToken ct) =>
        op.Plan.Steps.Count > options.DryRunStepLimit
            ? PlanRuns.StartAsync(ctx, op.Plan, ChangesetKinds.Named, null, options, ct)
            : PlanExecutor.ApplyAsync(ctx, op.Plan, ChangesetKinds.Named, ct);
}

internal sealed class RunContentMigrationHandler(IEnumerable<ContentMigration> migrations, PlanOptions options) : IOperationHandler<RunContentMigration, PlanApplyResult>
{
    public async ValueTask<PlanApplyResult> Handle(RunContentMigration op, OperationContext ctx, CancellationToken ct)
    {
        var migration = migrations.FirstOrDefault(m => m.Id == op.Migration)
            ?? throw Fail.NotFound(NotFoundReason.Migration, $"There is no content migration '{op.Migration}'.",
                $"Registered migrations: {string.Join(", ", migrations.Select(m => m.Id).DefaultIfEmpty("(none)"))}.");
        var changesetId = DeterministicId.Create(PlanNamespaces.Migrations, migration.Id);
        if (await ctx.Session.Schema.GetContentMigrationAsync(migration.Id, ct).ConfigureAwait(false) is { } applied &&
            await ctx.Content.GetChangesetAsync(applied, ct).ConfigureAwait(false) is { State: ChangesetStates.Published })
        {
            var seen = await ChangesetAccess.SeesAsync(ctx, applied, ct).ConfigureAwait(false);
            return new PlanApplyResult(seen ? applied : null, [], false, ctx.DryRun) { Migration = migration.Id, AlreadyApplied = true };
        }
        var existing = await ctx.Content.GetChangesetAsync(changesetId, ct).ConfigureAwait(false);
        var (steps, skipped) = await migration.PlanAsync(ctx, ct).ConfigureAwait(false);
        var plan = new PlanDocument
        {
            Changeset = new PlanChangeset
            {
                Title = $"Content migration {migration.Id}",
                // Running it again before it publishes writes into the same changeset.
                Id = existing is { State: ChangesetStates.Open } || existing is null ? changesetId : null,
            },
            Steps = steps,
            Publish = op.Publish,
        };
        if (plan.Steps.Count > options.DryRunStepLimit)
        {
            // Recorded as applied when the run finishes writing.
            return await PlanRuns.StartAsync(ctx, plan, ChangesetKinds.Migration, migration.Id, options, ct).ConfigureAwait(false) with { Skipped = skipped };
        }
        var result = await PlanExecutor.ApplyAsync(ctx, plan, ChangesetKinds.Migration, ct).ConfigureAwait(false);
        if (result.Changeset is { } written)
        {
            await ctx.Session.Schema.RecordContentMigrationAsync(migration.Id, written, ctx.Now, ctx.Actor.ToRef(), ct).ConfigureAwait(false);
        }
        return result with { Migration = migration.Id, Skipped = skipped };
    }
}

/// <summary>
/// Applies a plan document in the operation's transaction: one changeset, each step through the same handler its
/// operation uses (so every rule holds), upserting by deterministic id. Large plans apply in chunks as a resumable run
/// with M3 (ADR 0020); the steps are already idempotent, so a chunk that ran twice changes nothing.
/// </summary>
internal static class PlanExecutor
{
    /// <summary>
    /// Refuses a plan whose create steps give one entry different <c>publishedAt</c> times: the time belongs to the entry,
    /// not the variant, so the last one would win silently. Up front, before any write.
    /// </summary>
    internal static void ValidatePublishedTimes(PlanDocument plan, PlanNames names)
    {
        var first = new Dictionary<Guid, (int Index, PlanStep Step, DateTimeOffset At)>();
        for (var i = 0; i < plan.Steps.Count; i++)
        {
            var step = plan.Steps[i];
            if (step.Action != "create" || step.PublishedAt is not { } at)
            {
                continue;
            }
            Guid? id = step.Id ?? (step.Key is { } key ? names.IdOf(key) : null);
            if (id is null)
            {
                continue;
            }
            if (first.TryGetValue(id.Value, out var earlier))
            {
                if (earlier.At != at)
                {
                    throw Fail.Usage(UsageReason.BadInput,
                        $"{names.Describe(earlier.Step, earlier.Index)} and {names.Describe(step, i)} give the entry '{id}' different publishedAt times ({earlier.At:O} and {at:O}): publishedAt belongs to the entry, not the variant.",
                        "Give the entry one publishedAt time, or leave it off the other create steps.",
                        [new ProblemError($"/steps/{i}/publishedAt", "badInput", $"Differs from step {earlier.Index}'s publishedAt")]);
                }
            }
            else
            {
                first[id.Value] = (i, step, at);
            }
        }
    }

    public static async ValueTask<PlanApplyResult> ApplyAsync(OperationContext ctx, PlanDocument plan, string kind, CancellationToken ct)
    {
        if (plan.Version != 1)
        {
            throw Fail.Usage(UsageReason.BadInput, $"The plan has version {plan.Version}; this version of Aronia applies version 1.", "Write the plan in format version 1.");
        }
        if (plan.Publish && !ctx.Actor.HasPermission(Operations.Access.Permissions.ContentPublish))
        {
            // The executor checks this before the handler (IRequiresPermissions); a migration's plan is built here.
            throw Fail.Refused(RefusedReason.MissingPermission, "The plan publishes its changeset, which needs the permission 'content.publish'.",
                "Apply it without publish: true, and have someone who may publish publish the changeset.");
        }
        if (plan.Steps.Any(s => s.PublishedAt is not null) && !ctx.Actor.HasPermission(Operations.Access.Permissions.ContentBackdate))
        {
            // As for publish above: a content migration's plan is built here, and its operation doesn't declare it.
            throw Fail.Refused(RefusedReason.MissingPermission, "The plan gives entries an original publish time (publishedAt), which needs the permission 'content.backdate'.",
                "Leave out publishedAt, or have someone whose role names content.backdate apply it.");
        }
        var names = new PlanNames(plan);
        ValidatePublishedTimes(plan, names);
        ValidateParentOrder(ctx, plan, names);
        Guid IdOf(string key) => names.IdOf(key);

        // Every entry the plan touches is locked before its first write (ADR 0022), with what publishing it may move;
        // the entries keyless create steps make get their ids now, so they are among them.
        var keyless = KeylessIds(ctx, plan, 0, plan.Steps.Count);
        if (plan.Publish)
        {
            // A plan that publishes takes the publish lock before its entries, as every publish does (ADR 0022's order): a
            // publish holding it may be waiting for those entries, or for the lock that covers them all.
            await ctx.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
        }
        // The changeset: the open one the plan names, or a new one. What a corrected plan replaces (the untouched
        // changesets of failed or cancelled runs of the same actor that hold entries it creates) is found first, then
        // the named changeset and those candidates are locked exclusively together, in id order, before any entry or
        // placement lock: a plan naming a changeset has it to itself and reads its state under the lock, and plans
        // locking several changesets take them in one order so they can't deadlock (ADR 0022).
        Guid? namedId = plan.Changeset?.Id;
        ChangesetRow? existing = namedId is { } named
            ? await ctx.Content.GetChangesetAsync(named, ct).ConfigureAwait(false)
            : null;
        IReadOnlyList<Guid> candidates = kind == ChangesetKinds.Sync
            ? []
            : await FailedRunChangesets.FindAsync(ctx, CreateIds(plan, IdOf), namedId, ct).ConfigureAwait(false);
        var changesetLocks = new SortedSet<Guid>(candidates);
        var lockNamed = namedId is { } lockedName && existing is not null && !ctx.CreatedChangesets.Contains(lockedName);
        if (lockNamed)
        {
            changesetLocks.Add(namedId!.Value);
        }
        var candidateRows = new List<ChangesetRow>();
        foreach (var id in changesetLocks)
        {
            if (lockNamed && id == namedId)
            {
                existing = await ChangesetRules.LockAsync(ctx, id, exclusive: true, ct).ConfigureAwait(false);
            }
            else if (await ctx.Content.LockChangesetAsync(id, exclusive: true, ct).ConfigureAwait(false) is { } candidate)
            {
                candidateRows.Add(candidate);
            }
        }
        if (existing is not null && existing.State != ChangesetStates.Open)
        {
            throw ChangesetRules.NotOpen(existing, "Apply the plan into a new changeset (leave out changeset.id).");
        }
        // A corrected plan applied over the changeset of a failed or cancelled run of the same actor replaces that
        // changeset: its entries are locked with the plan's own, and it is abandoned before the new changeset is made.
        IReadOnlyList<FailedRunChangesets.Replacement> replacing = [];
        foreach (var candidate in candidateRows)
        {
            if (await FailedRunChangesets.ReplacementAsync(ctx, candidate, ct).ConfigureAwait(false) is { } replacement)
            {
                replacing = [.. replacing, replacement];
            }
        }
        var locked = await LockAsync(ctx, plan, IdOf, ct, keyless.Values, plan.Publish ? existing?.Id : null,
            replacing.SelectMany(r => r.Entries)).ConfigureAwait(false);
        if (plan.Publish && existing is not null)
        {
            // A publishing plan's confirm token binds to what the changeset holds, not only to the plan's own entries.
            ctx.Observe($"changeset-content:{existing.Id}", await ChangesetRules.ContentHashAsync(ctx, existing.Id, ct).ConfigureAwait(false));
        }
        foreach (var replacement in replacing)
        {
            await FailedRunChangesets.RemoveAsync(ctx, replacement, ct).ConfigureAwait(false);
        }

        Guid changesetId;
        var createdHere = false;
        if (existing is not null)
        {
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
            // A confirm token binds to what the plan changes, not to the new changeset's id.
            ctx.ObserveAs(changesetId, "plan-changeset");
        }

        var results = new List<PlanStepResult>();
        var warnings = new List<WriteWarning>();
        var tracking = plan.Publish ? null : new PlanWarnings();
        var assets = AssetIndex.Build(plan);
        var assetTypes = await ResolveAssetTypesAsync(ctx, names, assets, changesetId, ct).ConfigureAwait(false);
        var projections = ctx.DeferredProjections = CanDeferProjections(plan.Steps) ? new DeferredProjections(changesetId) : null;
        try
        {
            // Markdown's key links (aronia:$routes) name the plan's entries as $key does; the first key-link scan
            // and the steps share what each value's parse made.
            ctx.MarkdownKeys = key => IdOf(key);
            ctx.ParsedMarkdown = new Dictionary<string, Aronia.Content.MarkdownResult>(StringComparer.Ordinal);
            names.ParsedMarkdown = ctx.ParsedMarkdown;
            names.PutOffKeyLinks();
            var createdFirst = await CreateFirstAsync(ctx, plan, 0, plan.Steps.Count, changesetId, names, keyless, locked, ct).ConfigureAwait(false);
            for (var index = 0; index < plan.Steps.Count; index++)
            {
                var step = plan.Steps[index];
                try
                {
                    results.Add(await ApplyStepAsync(ctx, step, index, changesetId, IdOf, assets, warnings, names, createdFirst, tracking, ct).ConfigureAwait(false));
                }
                catch (ProblemException ex)
                {
                    // The step is named, so the plan can be fixed and applied again.
                    throw names.Annotate(ex, step, index);
                }
            }
            if (names.PutOffProblem() is { } problem)
            {
                throw problem;
            }
            if (tracking is not null)
            {
                warnings.AddRange(await tracking.FinishAsync(ctx, changesetId, names, ct).ConfigureAwait(false));
            }
            results = await NameAsync(ctx, results, changesetId, ct).ConfigureAwait(false);
            for (var i = 0; i < results.Count; i++)
            {
                var result = results[i];
                results[i] = result with { Key = names.KeyOf(plan.Steps[result.Index], result.Entry) };
            }
        }
        finally
        {
            ctx.MarkdownKeys = null;
            ctx.ParsedMarkdown = null;
            names.ParsedMarkdown = null;
            ctx.PlanEntries = null;
            ctx.DeferredProjections = null;
        }

        var published = false;
        var drafts = await ctx.Content.GetChangesetDraftsAsync(changesetId, ct).ConfigureAwait(false);
        var changes = await ctx.Content.GetChangesAsync(changesetId, ct).ConfigureAwait(false);
        var hasContent = drafts.Count > 0 || changes.Count > 0;
        if (hasContent && createdHere && !plan.Publish && plan.Changeset?.Id is null && await RepeatsSharedDraftsAsync(ctx, changesetId, drafts, ct).ConfigureAwait(false))
        {
            // Each apply would leave another changeset for review that holds only what the shared drafts already have.
            hasContent = false;
            results = [.. results.Select(r => r.Outcome == "updated" ? r with { Outcome = "unchanged" } : r)];
            warnings.Clear();
        }
        warnings.AddRange(AssetConflictWarnings(assets, assetTypes, names, ctx.Schema));
        if (!hasContent && createdHere)
        {
            // Nothing drifted: applying the plan again leaves no empty changeset behind.
            await ctx.Content.DeleteChangesetAsync(changesetId, ct).ConfigureAwait(false);
            ctx.DiscardEvents(changesetId);
            return new PlanApplyResult(null, results, false, ctx.DryRun) { Warnings = CapWarnings(warnings) };
        }
        if (!createdHere && hasContent
            && await UnnamedEntriesAsync(ctx, plan, changesetId, [.. results.Select(r => r.Entry)], changes, plan.Publish, ct).ConfigureAwait(false) is { } unnamed)
        {
            warnings.Add(unnamed);
        }
        if (projections is not null && !(plan.Publish && hasContent))
        {
            // Publishing validates and writes from the drafts, and removes the changeset's draft documents: they needn't be made for it.
            await DraftProjection.ProjectDeferredAsync(ctx, projections, ct).ConfigureAwait(false);
        }
        if (plan.Publish && hasContent)
        {
            // The steps observed the state they were applied to; publishing reads what they wrote.
            ctx.SealObservations();
            // The plan locked every entry publishing needs before its first write; publishing doesn't entry-lock the
            // drafted pages it projects again, reading them under the draft-routes lock instead.
            var entriesLocked = ctx.EntriesLocked;
            ctx.EntriesLocked = true;
            try
            {
                await ctx.StepAsync(new PublishChangesetHandler(), new PublishChangeset { Changeset = changesetId }, ct).ConfigureAwait(false);
            }
            catch (ProblemException e) when (createdHere && e.Problem.Reason is "approvalRequired" or "approvalStale")
            {
                // The plan is one transaction: refused, none of it is kept, so the publish's own fix (a review of the
                // changeset, its approval page) would name a changeset that was rolled back.
                throw Fail.Refused(RefusedReason.ApprovalRequired,
                    $"{e.Problem.Detail} Applying a plan is one transaction, so nothing of it was kept.",
                    "Apply the plan without publishing (publish: false in the plan, or aronia apply --no-publish / aronia seed --no-publish), request a review of its changeset (changesets.requestReview), and have a person approve and publish it.");
            }
            finally
            {
                ctx.EntriesLocked = entriesLocked;
            }
            published = true;
        }
        return new PlanApplyResult(changesetId, results, published, ctx.DryRun) { Warnings = CapWarnings(warnings) };
    }

    /// <summary>
    /// Whether all a changeset holds is drafts of parts that aren't published, each showing what the part's shared draft does
    /// (a write into a changeset is compared with what the changeset shows, not with the shared draft).
    /// </summary>
    private static async ValueTask<bool> RepeatsSharedDraftsAsync(OperationContext ctx, Guid changesetId, IReadOnlyList<DraftRow> drafts, CancellationToken ct)
    {
        if ((await ctx.Content.GetChangesAsync(changesetId, ct).ConfigureAwait(false)).Count > 0)
        {
            return false;
        }
        var inputs = await ctx.Content.GetEntryInputsAsync([.. drafts.Select(d => d.EntryId).Distinct()], ct).ConfigureAwait(false);
        return inputs.Values.All(input => EntryLoader.Load(ctx, input, changesetId).AllParts.Where(p => p.Draft is not null).All(part =>
            part is { Published: null, SharedDraft: { } shared } &&
            JsonNode.DeepEquals(part.CurrentFields, (part with { Layer = null, Draft = shared, SharedInChangeset = null }).CurrentFields)));
    }

    /// <summary>
    /// Adds the entry's type and its title as a listing shows it to each step result, read once for all the entries after
    /// the steps ran (a step's own write doesn't hide its title). Reads aren't part of what a confirm token binds to, since
    /// the entries the plan wrote differ between its dry run and its real call.
    /// </summary>
    internal static ValueTask<List<PlanStepResult>> NameAsync(OperationContext ctx, IReadOnlyList<PlanStepResult> steps, Guid changeset, CancellationToken ct)
    {
        if (steps.Count == 0)
        {
            return ValueTask.FromResult<List<PlanStepResult>>([]);
        }
        return ctx.UnobservedAsync(async () =>
        {
            var inputs = new Dictionary<Guid, EntryInputs>();
            var missing = new List<Guid>();
            var asked = new HashSet<Guid>();
            var keys = EntryLoader.SummaryKeys(ctx.Schema);
            foreach (var step in steps)
            {
                if (!asked.Add(step.Entry))
                {
                    continue;
                }
                if (ctx.PlanEntries?.TryGetInputs(step.Entry, out var held) == true)
                {
                    // Whole documents: a title is read from as little of them as one read from storage is.
                    inputs[step.Entry] = PlanEntries.Cut(held, keys);
                }
                else
                {
                    missing.Add(step.Entry);
                }
            }
            if (missing.Count > 0)
            {
                foreach (var (id, input) in await EntryLoader.SummaryInputsAsync(ctx, missing, ct).ConfigureAwait(false))
                {
                    inputs[id] = input;
                }
            }
            var named = new List<PlanStepResult>(steps.Count);
            foreach (var step in steps)
            {
                if (!inputs.TryGetValue(step.Entry, out var input))
                {
                    named.Add(step);
                    continue;
                }
                var type = EntryLoader.CurrentType(ctx.Schema, input.Entry.Type);
                string? title = null;
                if (ctx.Actor.ReadsContent && ctx.Actor.ReadsSite(input.Entry.SiteId) && ctx.Schema.FindType(type) is not null)
                {
                    // A deleted or unpublished entry keeps the title it had before this changeset's change.
                    var shown = input with
                    {
                        Changes = [.. input.Changes.Where(c => !(c.ChangesetId == changeset && c.Kind is ChangeKinds.Delete or ChangeKinds.Unpublish))],
                    };
                    var (loaded, _) = FindEntriesHandler.LoadForSummary(ctx, shown, changeset);
                    title = EntryLoader.Title(loaded.Type, loaded.CurrentFields(FindEntriesHandler.SummaryLocale(ctx, loaded)));
                }
                named.Add(step with { Type = type, Title = title });
            }
            return named;
        });
    }

    /// <summary>At most 100 warnings fit in a result; a closing warning counts the rest.</summary>
    internal static IReadOnlyList<WriteWarning> CapWarnings(IReadOnlyList<WriteWarning> warnings)
    {
        const int max = 100;
        if (warnings.Count <= max)
        {
            return warnings;
        }
        var rest = warnings.Count - max;
        return [.. warnings.Take(max), new WriteWarning("moreWarnings", null, $"{rest} more warning(s) were not shown.") { Count = rest }];
    }

    /// <summary>The most entries an <c>unnamedEntries</c> warning names; <c>count</c> has the total.</summary>
    internal const int MaxNamedUnnamedEntries = 10;

    /// <summary>Whether a create step makes an entry with a fresh id (no key or id to name it by on another apply).</summary>
    internal static bool IsKeylessCreate(PlanStep step) =>
        step.Action == "create" && Mode(step) != "update" && step.Id is null && step.Key is null;

    /// <summary>
    /// Warns for entries the changeset created that no step of the plan names or touches; an edit of an entry that
    /// existed before the changeset isn't a leftover. Lists type and id only (the changeset view shows titles under
    /// the reader's rights), removes and refuses nothing.
    /// </summary>
    internal static async ValueTask<WriteWarning?> UnnamedEntriesAsync(OperationContext ctx, PlanDocument plan, Guid changesetId,
        IReadOnlyCollection<Guid> touched, IReadOnlyList<ChangeRow> changes, bool published, CancellationToken ct)
    {
        var created = changes.Where(c => c.Kind == ChangeKinds.Create).Select(c => c.EntryId).Distinct().ToList();
        if (created.Count == 0)
        {
            return null;
        }
        var named = new HashSet<Guid>([.. touched, .. NamedIds(plan, new PlanNames(plan))]);
        var unnamed = created.Where(id => !named.Contains(id)).Order().ToList();
        if (unnamed.Count == 0)
        {
            return null;
        }
        var shown = unnamed.Take(MaxNamedUnnamedEntries).ToList();
        var heads = await ctx.Content.GetEntryHeadsAsync(shown, ct).ConfigureAwait(false);
        var count = unnamed.Count;
        var listed = string.Join(", ", shown.Select(id => $"{(heads.TryGetValue(id, out var head) ? head.Type : "entry")} ({id})"));
        if (shown.Count < count)
        {
            listed += $", and {count - shown.Count} more";
        }
        var message = $"The changeset also {(published ? "held" : "holds")} {count} {(count == 1 ? "entry" : "entries")} created in this changeset that this plan doesn't name: {listed}. " +
            (published
                ? $"They were published with it. To leave one out next time, apply the plan with publish: false, show the changeset with aronia cs show {changesetId}, and take it out with changesets.removeEntry before publishing."
                : $"Show the changeset with aronia cs show {changesetId} (changesets.get); take one out with changesets.removeEntry (aronia op changesets.removeEntry changeset={changesetId} entry=<entry id>).");
        return new WriteWarning("unnamedEntries", null, message)
        {
            Count = count,
            Entries = shown,
        };
    }

    /// <summary>Every entry the plan names or touches: its create steps' ids, targets, parents, neighbours, assets and references.</summary>
    private static IEnumerable<Guid> NamedIds(PlanDocument plan, PlanNames names)
    {
        Guid IdOf(string key) => names.IdOf(key);
        var creates = CreateSteps(plan, names);
        foreach (var step in plan.Steps)
        {
            if (step.Action == "create" && (step.Id ?? (step.Key is { } key ? IdOf(key) : null)) is { } id)
            {
                yield return id;
            }
            foreach (var asset in AssetValues(step.Fields))
            {
                yield return AssetId(asset.Sha256, IdOf);
            }
            foreach (var referenced in Referenced(step, names, creates))
            {
                yield return referenced;
            }
        }
    }

    /// <summary>
    /// Applies a slice of a plan's steps into its changeset, in the operation's transaction: a chunk of a large plan's
    /// run (ADR 0020). Steps upsert by deterministic id, so a chunk applied twice changes nothing the second time.
    /// Returns the steps' results and the warnings of this chunk (for the entries its steps wrote).
    /// </summary>
    public static async ValueTask<(List<PlanStepResult> Steps, IReadOnlyList<WriteWarning> Warnings)> ApplyStepsAsync(OperationContext ctx, PlanDocument plan, PlanNames names, AssetIndex assets, Guid changesetId, int offset,
        int count, CancellationToken ct)
    {
        // The chunk writes into its changeset, which may be shared with another plan or write: take its lock exclusively
        // before any entry or placement lock, whatever its steps change, so it has the changeset to itself (ADR 0022).
        // Its state is checked under the lock; a changeset that left the writable states between chunks refuses it.
        var changeset = await ChangesetRules.LockAsync(ctx, changesetId, exclusive: true, ct).ConfigureAwait(false);
        ChangesetRules.EnsureWritable(changeset);
        var chunk = plan with { Steps = [.. plan.Steps.Skip(offset).Take(count)] };
        Guid IdOf(string key) => names.IdOf(key);
        var keyless = KeylessIds(ctx, plan, offset, chunk.Steps.Count);
        // The entries of later chunks that this chunk makes first (CreateFirstAsync) are written here too, and may replace an
        // entry left behind in a finished changeset (ExistingAsync): they are locked with the chunk's own.
        var locked = await LockAsync(ctx, chunk, IdOf, ct, [.. keyless.Values, .. LaterCreates(ctx, plan, offset, chunk.Steps.Count, names)]).ConfigureAwait(false);
        var results = new List<PlanStepResult>();
        var warnings = new List<WriteWarning>();
        var tracking = plan.Publish ? null : new PlanWarnings();
        var projections = ctx.DeferredProjections = CanDeferProjections(chunk.Steps) ? new DeferredProjections(changesetId) : null;
        try
        {
            ctx.MarkdownKeys = key => IdOf(key);
            ctx.ParsedMarkdown = new Dictionary<string, Aronia.Content.MarkdownResult>(StringComparer.Ordinal);
            names.ParsedMarkdown = ctx.ParsedMarkdown;
            var created = await CreateFirstAsync(ctx, plan, offset, chunk.Steps.Count, changesetId, names, keyless, locked, ct).ConfigureAwait(false);
            for (var i = 0; i < chunk.Steps.Count; i++)
            {
                var step = chunk.Steps[i];
                try
                {
                    results.Add(await ApplyStepAsync(ctx, step, offset + i, changesetId, IdOf, assets, warnings, names, created, tracking, ct).ConfigureAwait(false));
                }
                catch (ProblemException ex)
                {
                    throw names.Annotate(ex, step, offset + i);
                }
            }
            if (tracking is not null)
            {
                warnings.AddRange(await tracking.FinishAsync(ctx, changesetId, names, ct).ConfigureAwait(false));
            }
        }
        finally
        {
            ctx.MarkdownKeys = null;
            ctx.ParsedMarkdown = null;
            names.ParsedMarkdown = null;
            ctx.PlanEntries = null;
            ctx.DeferredProjections = null;
        }
        if (projections is not null)
        {
            // Each chunk commits, and is previewed until the last one: also of a plan that publishes.
            await DraftProjection.ProjectDeferredAsync(ctx, projections, ct).ConfigureAwait(false);
        }
        return (results, warnings);
    }

    /// <summary>
    /// Whether steps only create entries and set their fields, so none of them reads what the ones before it projected: their draft documents and
    /// routes can wait for the last step. Moving, placing, deleting, unpublishing and changing a visibility find the pages below by them.
    /// </summary>
    internal static bool CanDeferProjections(IReadOnlyList<PlanStep> steps) =>
        steps.All(s => s.Action is "create" or "set" && s.Visibility is null && s.After is null && s.Before is null);

    private static async ValueTask<PlanStepResult> ApplyStepAsync(OperationContext ctx, PlanStep step, int index, Guid changeset, Func<string, Guid> idOf,
        AssetIndex assets, List<WriteWarning> warnings, PlanNames names, IReadOnlyDictionary<int, Guid> created, PlanWarnings? tracking,
        CancellationToken ct)
    {
        if (step.PublishedAt is not null && step.Action != "create")
        {
            throw Fail.Usage(UsageReason.BadInput, $"{names.Describe(step, index)}: publishedAt goes on a create step.", errors: [new ProblemError($"/steps/{index}/publishedAt", "badInput", step.Action)]);
        }
        var result = await ApplyActionAsync(ctx, step, index, changeset, idOf, assets, warnings, names, created, tracking, ct).ConfigureAwait(false);
        if (step.PublishedAt is { } publishedAt && result.Outcome != "created"
            && await OriginalPublishTimes.SetAsync(ctx, result.Entry, changeset, publishedAt, $"/steps/{index}/publishedAt", ct).ConfigureAwait(false))
        {
            ctx.PlanEntries?.Clear();
            if (result.Outcome == "unchanged")
            {
                // An entry the plan made before isn't published yet, and takes the time it gives now.
                result = result with { Outcome = "updated" };
            }
        }
        if (step.Visibility is not { } visibility)
        {
            return result;
        }
        if (step.Action is not ("create" or "set"))
        {
            throw Fail.Usage(UsageReason.BadInput, $"{names.Describe(step, index)}: visibility goes on a create or set step.", errors: [new ProblemError($"/steps/{index}/visibility", "badInput", step.Action)]);
        }
        // The entry's own visibility, in the plan's changeset (applied when it publishes), as entries.setVisibility sets it.
        var set = await ctx.StepAsync(new SetVisibilityHandler(), new SetEntryVisibility { Entry = new EntryRef(result.Entry), Visibility = visibility, Changeset = changeset }, ct)
            .ConfigureAwait(false);
        return set.Unchanged || result.Outcome != "unchanged" ? result : result with { Outcome = "updated" };
    }

    private static async ValueTask<PlanStepResult> ApplyActionAsync(OperationContext ctx, PlanStep step, int index, Guid changeset, Func<string, Guid> idOf,
        AssetIndex assets, List<WriteWarning> warnings, PlanNames names, IReadOnlyDictionary<int, Guid> created, PlanWarnings? tracking,
        CancellationToken ct)
    {
        void Warn(EntryWriteResult updated)
        {
            // What the plan's author should act on: a locale given to a step that sets invariant fields only, and the
            // notes of a rich-text conversion (Markdown or HTML) at the step's path.
            string? name = null;
            foreach (var warning in updated.Warnings.Where(w => w.Code is "invariantFields" or "markdownUnsupported" or "htmlUnsupported"))
            {
                warnings.Add(warning with
                {
                    Path = $"/steps/{index}{(warning.Path ?? "")}",
                    Message = $"{name ??= names.Describe(step, index)}: {warning.Message}",
                });
            }
            // The final state's field warnings are read once all the plan's steps have run.
            if (tracking is not null && (updated.Changes.Count > 0 || (!updated.Unchanged && step.Action == "create")))
            {
                tracking.Wrote(updated.Entry.Id, updated.Entry.Locale, step, index);
            }
        }

        var expanded = step.Fields is null ? null : (JsonObject?)await ExpandAssetsAsync(ctx, step.Fields, index, step.Locale, changeset, idOf, names, assets, ct).ConfigureAwait(false);
        var fields = expanded is null ? null : (JsonObject)ResolveKeys(expanded, idOf, names, null)!;
        switch (step.Action)
        {
            case "create":
            {
                var mode = Mode(step);
                if (created.TryGetValue(index, out var made))
                {
                    // Created (without fields) before the first step, so steps before this one could refer to it; placed
                    // after or before a sibling now, among the siblings as the steps before it left them.
                    await UpdateAsync(ctx, made, step.Locale, fields, changeset, Warn, ct).ConfigureAwait(false);
                    if ((step.After ?? step.Before) is not null)
                    {
                        await CreateEntryHandler.PlaceAsync(ctx, changeset, made, Neighbour(step.After, idOf), Neighbour(step.Before, idOf), ct).ConfigureAwait(false);
                        // Placing may re-key its siblings.
                        ctx.PlanEntries?.Clear();
                    }
                    if (tracking is not null)
                    {
                        // The entry was created in this plan, even when its fields changed nothing from the defaults: its
                        // final state's warnings belong to this step.
                        var row = ctx.PlanEntries?.TryGetRow(made, out var known) == true ? known : await ctx.Content.GetEntryAsync(made, ct).ConfigureAwait(false);
                        var locale = row is not null && ctx.Schema.FindType(row.Type) is { } madeType ? EntryLoader.ResolveLocale(ctx, row, madeType, step.Locale) : step.Locale;
                        tracking.Wrote(made, locale, step, index);
                    }
                    return new PlanStepResult(index, "create", made, "created");
                }
                var id = step.Id ?? (step.Key is { } key ? idOf(key) : ctx.NewId());
                var existing = await ExistingAsync(ctx, id, changeset, ct).ConfigureAwait(false);
                if (existing is null)
                {
                    if (mode == "update")
                    {
                        throw Fail.NotFound(NotFoundReason.Entry, $"There is no entry '{id}' to update.");
                    }
                    var entry = await CreateAsync(ctx, step, id, fields, changeset, idOf, ct).ConfigureAwait(false);
                    Warn(entry);
                    tracking?.Wrote(entry.Entry.Id, entry.Entry.Locale, step, index);
                    return new PlanStepResult(index, "create", entry.Entry.Id, "created");
                }
                if (mode == "create")
                {
                    throw Fail.Conflict(ConflictReason.EntryExists, $"The entry '{id}' already exists.", "Use mode upsert (the default) to update it.");
                }
                if (ctx.Schema.FindType(existing.Type)?.Key != ctx.Schema.FindType(step.Create!)?.Key)
                {
                    throw Fail.Conflict(ConflictReason.EntryExists, $"The entry '{id}' is a '{existing.Type}', not a '{step.Create}'.", "Give the step another key.");
                }
                var outcome = await UpdateAsync(ctx, id, step.Locale, fields, changeset, Warn, ct).ConfigureAwait(false);
                if (tracking is not null && mode != "update" && existing.CreatedIn == changeset && outcome != "unchanged")
                {
                    // An entry this plan created in an earlier chunk: its create step still owns its final state's warnings.
                    var locale = ctx.Schema.FindType(existing.Type) is { } madeType ? EntryLoader.ResolveLocale(ctx, existing, madeType, step.Locale) : step.Locale;
                    tracking.Wrote(id, locale, step, index);
                }
                if ((step.After ?? step.Before) is not null)
                {
                    // An existing page goes where the step says, unless it is there already.
                    var placed = await ctx.StepAsync(new MoveEntryHandler(), new MoveEntry
                    {
                        Entry = new EntryRef(id),
                        After = Neighbour(step.After, idOf),
                        Before = Neighbour(step.Before, idOf),
                        Changeset = changeset,
                    }, ct).ConfigureAwait(false);
                    outcome = placed.Unchanged || outcome != "unchanged" ? outcome : "moved";
                }
                return new PlanStepResult(index, "create", id, outcome);
            }
            case "set":
            {
                var id = Target(step.Set!, idOf);
                return new PlanStepResult(index, "set", id, await UpdateAsync(ctx, id, step.Locale, fields, changeset, Warn, ct).ConfigureAwait(false));
            }
            case "move":
            {
                var id = Target(step.Move!, idOf);
                var site = await MoveSiteAsync(ctx, step, index, id, changeset, ct).ConfigureAwait(false);
                var parent = step.Parent is null ? (Guid?)null : await ParentAsync(ctx, step, site, idOf, ct).ConfigureAwait(false);
                var moved = await ctx.StepAsync(new MoveEntryHandler(), new MoveEntry
                {
                    Entry = new EntryRef(id),
                    Parent = parent is { } p ? new EntryRef(p) : null,
                    Root = parent is null ? true : null,
                    After = Neighbour(step.After, idOf),
                    Before = Neighbour(step.Before, idOf),
                    Changeset = changeset,
                }, ct).ConfigureAwait(false);
                return new PlanStepResult(index, "move", id, moved.Unchanged ? "unchanged" : "moved");
            }
            case "delete":
            {
                var id = Target(step.Delete!, idOf);
                var deleted = await ctx.StepAsync(new DeleteEntryHandler(), new DeleteEntry { Entry = new EntryRef(id), Changeset = changeset }, ct).ConfigureAwait(false);
                return new PlanStepResult(index, "delete", id, deleted.Unchanged ? "unchanged" : "deleted");
            }
            case "unpublish":
            {
                var id = Target(step.Unpublish!, idOf);
                // With a locale, only that variant comes down.
                var done = await ctx.StepAsync(new UnpublishEntryHandler(), new UnpublishEntry
                {
                    Entry = new EntryRef(id),
                    Locales = step.Locale is { } locale ? [locale] : null,
                    Changeset = changeset,
                }, ct).ConfigureAwait(false);
                return new PlanStepResult(index, "unpublish", id, done.Unchanged ? "unchanged" : "unpublished");
            }
            default:
                throw Fail.Usage(UsageReason.BadInput, "A step names one of create, set, move, delete or unpublish.");
        }
    }

    /// <summary>
    /// The site of the page a <c>move</c> step moves, which is where its parent is (null for an entry of no site, which the move
    /// refuses). A <c>site</c> the step names must be that one.
    /// </summary>
    private static async ValueTask<string?> MoveSiteAsync(OperationContext ctx, PlanStep step, int index, Guid id, Guid changeset, CancellationToken ct)
    {
        CheckMoveSite(ctx, step.Site);
        // The plan read the pages its steps name. One it didn't find, or that the actor doesn't read, is loaded for the answer
        // the move itself would give.
        if (ctx.PlanEntries?.TryGetSite(id, out var site) != true || !ctx.Actor.ReadsSite(site))
        {
            site = (await EntryLoader.LoadAsync(ctx, new EntryRef(id), lockEntry: false, ct, layer: changeset).ConfigureAwait(false)).Entry.SiteId;
        }
        if (step.Site is { } named && site is not null && named != site)
        {
            throw WrongMoveSite(site, named, $"/steps/{index}/site");
        }
        return site;
    }

    /// <summary>A <c>move</c> step's <c>site</c> is one the host serves and the actor reads.</summary>
    internal static void CheckMoveSite(OperationContext ctx, string? named)
    {
        if (named is not null && (ctx.Registry.FindServedSite(named) is null || !ctx.Actor.ReadsSite(named)))
        {
            throw CreateEntryHandler.UnservedSite(ctx, named);
        }
    }

    internal static ProblemException WrongMoveSite(string site, string named, string pointer) =>
        Fail.Usage(UsageReason.BadInput, $"The page is in the site '{site}', not '{named}': a page moves only within its site.", "Leave out 'site'.",
            [new ProblemError(pointer, "badInput", $"The page is in the site '{site}', not '{named}'")]);

    /// <summary>
    /// What <c>entries.create</c> asks first (<see cref="EntryLimits.RequireSite"/>), for a create step before the plan looks at
    /// anything for it. A step that upserts an entry the actor reads creates nothing, and one that
    /// only updates never does.
    /// </summary>
    private static async ValueTask RequireStepSiteAsync(OperationContext ctx, PlanStep step, Guid id, CancellationToken ct)
    {
        IReadOnlyList<string> permissions = [Operations.Access.Permissions.ContentWrite];
        if (EntryLimits.Unlimited(ctx, permissions) || Mode(step) == "update")
        {
            return;
        }
        var row = ctx.PlanEntries?.TryGetRow(id, out var known) == true ? known : await ctx.Content.GetEntryAsync(id, ct).ConfigureAwait(false);
        if (row is null || !ctx.Actor.ReadsSite(row.SiteId))
        {
            var type = CreateEntryHandler.ResolveType(ctx.Schema, step.Create!);
            EntryLimits.RequireSite(ctx, CreateEntryHandler.CheckSite(ctx, type, step.Site), permissions);
        }
    }

    /// <summary>
    /// The entry a create step (or a <c>$asset</c> value) upserts by id, as the plan's changeset sees it: null when there is
    /// none, so the step creates it. One in a site the actor doesn't read counts as none, as in <c>plans.check</c>; the create
    /// then refuses the taken id as <c>entries.create</c> does. An entry that exists only in another changeset is either left over from one that was
    /// abandoned or published without taking it along (nothing can reach it any more, so it is removed and the step creates
    /// the entry afresh), or still in a changeset that isn't finished, which the step refuses, naming that changeset.
    /// </summary>
    private static async ValueTask<EntryRow?> ExistingAsync(OperationContext ctx, Guid id, Guid changeset, CancellationToken ct)
    {
        var row = ctx.PlanEntries?.TryGetRow(id, out var known) == true ? known : await ctx.Content.GetEntryAsync(id, ct).ConfigureAwait(false);
        if (row is not null && !ctx.Actor.ReadsSite(row.SiteId))
        {
            return null;
        }
        if (row?.CreatedIn is not { } createdIn || createdIn == changeset)
        {
            return row;
        }
        var other = await ctx.Content.GetChangesetAsync(createdIn, ct).ConfigureAwait(false);
        var extensions = new JsonObject { ["changeset"] = createdIn.ToString(), ["entry"] = id.ToString() };
        if (other is null || other.State is ChangesetStates.Abandoned or ChangesetStates.Published)
        {
            // Left behind: removed, unless something outside it names it (which its own changeset's end would have cleared).
            // The plan locked the id before its first write (LockAsync, LaterCreates).
            if (await ctx.Content.IsUnpublishedEntryHeldAsync(id, ct).ConfigureAwait(false))
            {
                throw Fail.Conflict(ConflictReason.EntryExists,
                    $"The entry '{id}' was left in the changeset {(other is null ? createdIn.ToString() : $"{ChangesetLabels.Of(other)} ({other.Id}, {other.State})")}, and other content names it, so the plan can't create it afresh.",
                    "Give the step another key or id.", extensions: extensions);
            }
            await ctx.Content.PurgeUnpublishedEntryAsync(id, createdIn, ct).ConfigureAwait(false);
            ctx.PlanEntries?.Clear();
            return null;
        }
        var hint = other.State switch
        {
            ChangesetStates.Open => $"Publish or abandon that changeset (changesets.abandon removes the entries created in it) and apply the plan again, or apply the plan into it (changeset.id: \"{other.Id}\").",
            ChangesetStates.Scheduled => "Unschedule that changeset first (changesets.unschedule), then publish or abandon it (changesets.abandon removes the entries created in it) and apply the plan again.",
            ChangesetStates.Failed => "Abandon that changeset (changesets.abandon removes the entries created in it), or unschedule it to reopen it and publish it, then apply the plan again.",
            ChangesetStates.Publishing => "Wait for that changeset's publish to finish, then apply the plan again.",
            _ => "Publish or abandon that changeset (changesets.abandon removes the entries created in it), then apply the plan again.",
        };
        throw Fail.Conflict(ConflictReason.EntryInAnotherChangeset,
            $"The entry '{id}' exists only in the changeset {ChangesetLabels.Of(other)} ({other.Id}, {other.State}), not in the one the plan applies into.",
            hint, extensions: extensions);
    }

    internal static EntryRef? Neighbour(JsonNode? target, Func<string, Guid> idOf) => target is null ? null : new EntryRef(Target(target, idOf));

    internal static string Mode(PlanStep step)
    {
        var mode = step.Mode ?? "upsert";
        return mode is "upsert" or "create" or "update" ? mode : throw Fail.Usage(UsageReason.BadInput, $"'mode' is '{mode}'; use upsert, create or update.");
    }

    /// <summary>Creates a create step's entry, with the fields given (none when it is created before the steps run).</summary>
    private static async ValueTask<EntryWriteResult> CreateAsync(OperationContext ctx, PlanStep step, Guid id, JsonObject? fields, Guid changeset, Func<string, Guid> idOf,
        CancellationToken ct, bool place = true)
    {
        var parent = step.Parent is null ? (EntryRef?)null : new EntryRef(await ParentAsync(ctx, step, step.Site, idOf, ct).ConfigureAwait(false));
        return await ctx.StepAsync(new CreateEntryHandler(), new CreateEntry
        {
            Type = step.Create!,
            Id = id,
            Site = step.Site,
            Parent = parent,
            After = place ? Neighbour(step.After, idOf) : null,
            Before = place ? Neighbour(step.Before, idOf) : null,
            Fields = fields,
            Locale = step.Locale,
            Changeset = changeset,
            PublishedAt = step.PublishedAt,
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// A fresh id for each create step from <paramref name="offset"/> (of <paramref name="count"/>) that names its entry
    /// by neither key nor id, by step index. Made before <see cref="LockAsync"/>, which locks them with the plan's other
    /// entries: <see cref="CreateFirstAsync"/> creates them, and their create steps write them through the handlers. Each is
    /// observed under its step's index, so a dry run's confirm token holds for the real call, which makes other ids.
    /// </summary>
    private static Dictionary<int, Guid> KeylessIds(OperationContext ctx, PlanDocument plan, int offset, int count)
    {
        var keyless = new Dictionary<int, Guid>();
        for (var i = offset; i < offset + count; i++)
        {
            var step = plan.Steps[i];
            if (step.Action == "create" && Mode(step) != "update" && step.Id is null && step.Key is null)
            {
                keyless[i] = ctx.NewId();
                // A confirm token binds to what the plan changes, not to the fresh id: the entry loader observes it.
                ctx.ObserveAs(keyless[i], $"plan-step-{i}");
            }
        }
        return keyless;
    }

    /// <summary>
    /// Creates, before the first of the steps from <paramref name="offset"/> runs, the entries their create steps make
    /// (in step order, a parent before its children), without their fields, so any step may refer to an entry the plan
    /// creates, before or after its create step (08: <c>$key</c> refers forward or backward), and pages are placed in the
    /// order of their steps. A step after the slice that creates an entry the slice refers to is created now too. The
    /// create steps then write their fields. Returns the entry each such step created, by step index.
    /// </summary>
    private static async ValueTask<Dictionary<int, Guid>> CreateFirstAsync(OperationContext ctx, PlanDocument plan, int offset, int count, Guid changeset,
        PlanNames names, IReadOnlyDictionary<int, Guid> keyless, IReadOnlyCollection<Guid> locked, CancellationToken ct)
    {
        Guid IdOf(string key) => names.IdOf(key);
        var creates = CreateSteps(plan, names);
        var wanted = WantedSteps(plan, offset, count, names, creates);
        wanted.UnionWith(keyless.Keys);

        // The steps read the entries the plan locked from what is read of them here, once (PlanEntries).
        ctx.PlanEntries = await PlanEntries.ReadAsync(ctx, locked, ct).ConfigureAwait(false);
        var made = new Dictionary<int, Guid>();
        var begun = new HashSet<int>();
        // The step being made on top, below it the steps that wait for it: a stack of its own, so how far a chain of parents
        // goes is a matter of memory only.
        var making = new Stack<(int Index, Queue<int> Before)>();
        foreach (var index in wanted)
        {
            await BeginAsync(index).ConfigureAwait(false);
            while (making.TryPeek(out var top))
            {
                if (top.Before.TryDequeue(out var before))
                {
                    await BeginAsync(before).ConfigureAwait(false);
                    continue;
                }
                making.Pop();
                try
                {
                    await MakeAsync(top.Index).ConfigureAwait(false);
                }
                catch (ProblemException ex)
                {
                    throw names.Annotate(ex, plan.Steps[top.Index], top.Index);
                }
            }
        }
        if (made.Count > 0)
        {
            // Creating them wrote what was read: read again, with the entries just made.
            ctx.PlanEntries = await PlanEntries.ReadAsync(ctx, locked, ct).ConfigureAwait(false);
        }
        return made;

        Guid EntryOf(int index) => keyless.TryGetValue(index, out var fresh) ? fresh : plan.Steps[index].Id ?? IdOf(plan.Steps[index].Key!);

        // Puts a step on the stack with the steps that come first: a parent the plan creates in a later step, and the entry its
        // route hangs from (below). One already begun is made, about to be, or waits for this one (a cycle, which the create refuses).
        async ValueTask BeginAsync(int index)
        {
            if (!begun.Add(index))
            {
                return;
            }
            var step = plan.Steps[index];
            try
            {
                await RequireStepSiteAsync(ctx, step, EntryOf(index), ct).ConfigureAwait(false);
                if (await ExistingAsync(ctx, EntryOf(index), changeset, ct).ConfigureAwait(false) is null)
                {
                    making.Push((index, new Queue<int>(Dependencies(ctx, step, names, creates))));
                }
            }
            catch (ProblemException ex)
            {
                throw names.Annotate(ex, step, index);
            }
        }

        async ValueTask MakeAsync(int index)
        {
            var step = plan.Steps[index];
            // A keyed singleton is created with its key (it is fixed once created).
            JsonObject? fields = null;
            var type = ctx.Schema.FindType(step.Create!);
            if (type?.SingletonKey is { } keyField && step.Fields?[keyField] is { } keyValue)
            {
                fields = new JsonObject { [keyField] = keyValue.DeepClone() };
            }
            // An entry whose route hangs from a reference (an article's category) is created with it: grant limits
            // judge a create where it is (docs/spec/09-security.md#grant-limits-m21), and without its anchor it would be
            // nowhere. A referenced entry the plan creates comes first.
            if (type?.Route?.Reference?.Field is { } anchorField && step.Fields?[anchorField] is { } anchorValue)
            {
                fields ??= [];
                fields[anchorField] = ResolveKeys(anchorValue.DeepClone(), IdOf, names, null);
            }
            made[index] = (await CreateAsync(ctx, step, EntryOf(index), fields, changeset, IdOf, ct, place: false).ConfigureAwait(false)).Entry.Id;
        }
    }

    /// <summary>
    /// The most later create steps that must be made before one step's entry can be: its parent (or the entry its route hangs
    /// from) in a later step, that one's in one later still, and so on. An export lists parents before their children, which
    /// needs none; one step's transaction makes them all, so a longer chain is refused before anything is written.
    /// </summary>
    internal const int MaxLaterParents = 100;

    /// <summary>
    /// Refuses a plan in which a create step needs more than <see cref="MaxLaterParents"/> later ones made first. The steps are
    /// gone through in their order, as <see cref="CreateFirstAsync"/> makes them, each once.
    /// </summary>
    internal static void ValidateParentOrder(OperationContext ctx, PlanDocument plan, PlanNames names)
    {
        var creates = CreateSteps(plan, names);
        var seen = new HashSet<int>();
        var chain = new Stack<(int Index, Queue<int> Before)>();
        foreach (var first in creates.Values.Order())
        {
            Begin(first);
            while (chain.TryPeek(out var top))
            {
                if (!top.Before.TryDequeue(out var before))
                {
                    chain.Pop();
                    continue;
                }
                Begin(before);
                if (chain.Count > MaxLaterParents + 1)
                {
                    throw Fail.Usage(UsageReason.TooComplex,
                        $"{names.Describe(plan.Steps[first], first)} comes before its parent, that one before its own, and so on through more than {MaxLaterParents} later steps.",
                        "List parents before their children: a plan can be any size then.",
                        [new ProblemError($"/steps/{first}", "tooComplex", $"more than {MaxLaterParents} later steps must be made first")]);
                }
            }
        }

        void Begin(int index)
        {
            if (!seen.Add(index))
            {
                return;
            }
            try
            {
                chain.Push((index, new Queue<int>(Dependencies(ctx, plan.Steps[index], names, creates))));
            }
            catch (ProblemException ex)
            {
                throw names.Annotate(ex, plan.Steps[index], index);
            }
        }
    }

    /// <summary>The first create step of each entry the plan creates with a known id (a key or an id), by that id.</summary>
    private static Dictionary<Guid, int> CreateSteps(PlanDocument plan, PlanNames names)
    {
        if (names.Creates is { } known)
        {
            return known;
        }
        var creates = new Dictionary<Guid, int>();
        for (var i = 0; i < plan.Steps.Count; i++)
        {
            var step = plan.Steps[i];
            if (step.Action == "create" && Mode(step) != "update" && (step.Id ?? (step.Key is { } key ? names.IdOf(key) : null)) is { } id)
            {
                creates.TryAdd(id, i);
            }
        }
        names.Creates = creates;
        return creates;
    }

    /// <summary>
    /// The create steps <see cref="CreateFirstAsync"/> runs first for the steps from <paramref name="offset"/> (of
    /// <paramref name="count"/>): the slice's own first creates, and those of later steps that the slice refers to.
    /// </summary>
    private static SortedSet<int> WantedSteps(PlanDocument plan, int offset, int count, PlanNames names, IReadOnlyDictionary<Guid, int> creates)
    {
        var wanted = new SortedSet<int>();
        for (var i = offset; i < offset + count; i++)
        {
            var step = plan.Steps[i];
            if (step.Action == "create" && (step.Id ?? (step.Key is { } key ? names.IdOf(key) : null)) is { } own && creates.TryGetValue(own, out var first) && first == i)
            {
                wanted.Add(i);
            }
            try
            {
                // With no step after the slice, the entries named are none to make first: what Markdown's key links name can wait for its step.
                foreach (var referenced in Referenced(step, names, creates, offset + count == plan.Steps.Count ? i : null))
                {
                    if (creates.TryGetValue(referenced, out var later) && later >= offset + count)
                    {
                        wanted.Add(later);
                    }
                }
            }
            catch (ProblemException ex)
            {
                // Before any step runs (a key link that can't name a key, a key without a namespace): named like a step's own.
                throw names.Annotate(ex, step, i);
            }
        }
        return wanted;
    }

    /// <summary>
    /// The create steps a create step's entry needs made before it: its parent's, and the entry its route hangs from
    /// (an article's category), when the plan creates them.
    /// </summary>
    private static IEnumerable<int> Dependencies(OperationContext ctx, PlanStep step, PlanNames names, IReadOnlyDictionary<Guid, int> creates)
    {
        Guid IdOf(string key) => names.IdOf(key);
        if (step.Parent is { } parent && !(parent is JsonObject o && o.ContainsKey("path")) && creates.TryGetValue(Target(parent, IdOf), out var parentStep))
        {
            yield return parentStep;
        }
        if (ctx.Schema.FindType(step.Create!)?.Route?.Reference?.Field is { } anchorField && step.Fields?[anchorField] is { } anchorValue)
        {
            var anchor = ResolveKeys(anchorValue.DeepClone(), IdOf, names, null);
            // A value of another type is no dependency: the create refuses it with the field's own problem.
            if (TryId(anchor is JsonObject reference ? reference["id"] : anchor, out var anchorId) && creates.TryGetValue(anchorId, out var anchorStep))
            {
                yield return anchorStep;
            }
        }
    }

    /// <summary>
    /// The entries of create steps after the slice from <paramref name="offset"/> (of <paramref name="count"/>) that
    /// <see cref="CreateFirstAsync"/> makes in the slice's transaction: those the slice refers to, with the parents and
    /// anchors they need first. A chunk locks them before it writes, as it does its own steps' entries.
    /// </summary>
    private static IEnumerable<Guid> LaterCreates(OperationContext ctx, PlanDocument plan, int offset, int count, PlanNames names)
    {
        var creates = CreateSteps(plan, names);
        var pending = new Stack<int>(WantedSteps(plan, offset, count, names, creates));
        var seen = new HashSet<int>();
        var ids = new List<Guid>();
        while (pending.TryPop(out var index))
        {
            if (!seen.Add(index))
            {
                continue;
            }
            var step = plan.Steps[index];
            ids.Add(step.Id ?? names.IdOf(step.Key!));
            try
            {
                foreach (var before in Dependencies(ctx, step, names, creates))
                {
                    pending.Push(before);
                }
            }
            catch (ProblemException ex)
            {
                throw names.Annotate(ex, step, index);
            }
        }
        return ids;
    }

    /// <summary>
    /// The entries a step names: its target, parent and neighbours, the <c>$key</c> references in its fields, and the ids
    /// in its fields of entries the plan creates (<paramref name="created"/>; an export refers by id). Given the step's index
    /// in <paramref name="putOff"/>, those of Markdown's key links are left out while the names put them off (<see cref="PlanNames.PutOff"/>).
    /// </summary>
    private static IEnumerable<Guid> Referenced(PlanStep step, PlanNames names, IReadOnlyDictionary<Guid, int> created, int? putOff = null)
    {
        Guid idOf(string key) => names.IdOf(key);
        foreach (var target in new[] { step.Set, step.Move, step.Delete, step.Unpublish, step.After, step.Before, step.Parent })
        {
            if (target is not null && !(target is JsonObject o && o.ContainsKey("path")))
            {
                yield return Target(target, idOf);
            }
        }
        foreach (var (field, value) in step.Fields ?? new JsonObject())
        {
            foreach (var id in Ids(value, field))
            {
                yield return id;
            }
        }

        IEnumerable<Guid> Ids(JsonNode? node, string field)
        {
            switch (node)
            {
                case JsonObject o when o.Count == 1 && o["$key"] is { } keyNode && TryString(keyNode, out var key):
                    yield return idOf(key);
                    break;
                case JsonObject o when putOff is { } index && o.Count == 1 && o["$markdown"] is JsonValue later &&
                    later.GetValueKind() == System.Text.Json.JsonValueKind.String && names.PutOff(later, field, step, index):
                    break;
                case JsonObject o when o.Count == 1 && o["$markdown"] is JsonValue markdown && markdown.TryGetValue<string>(out var text) && !IsFileReference(text):
                    foreach (var id in names.KeyLinks(text, field))
                    {
                        yield return id;
                    }
                    break;
                case JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.String && Guid.TryParse(v.GetValue<string>(), out var id) && created.ContainsKey(id):
                    yield return id;
                    break;
                case JsonObject o:
                    foreach (var (_, value) in o)
                    {
                        foreach (var id in Ids(value, field))
                        {
                            yield return id;
                        }
                    }
                    break;
                case JsonArray a:
                    foreach (var item in a)
                    {
                        foreach (var id in Ids(item, field))
                        {
                            yield return id;
                        }
                    }
                    break;
            }
        }
    }

    /// <summary>
    /// Locks, in one statement and in id order, the entries the plan's steps name (and parents), and, when it publishes,
    /// everything publishing it may lock: the entries its changeset already holds (<paramref name="changeset"/>), the
    /// stored subtrees of the tree pages among them, the pages drafted below those, and the drafted entries with
    /// anchors a publish may move. Entries in <paramref name="also"/> (those of changesets a corrected plan replaces)
    /// join only the final lock call. Returns the entries the steps name (the rest left out), which the steps then read
    /// from <see cref="PlanEntries"/>.
    /// </summary>
    internal static async ValueTask<IReadOnlyCollection<Guid>> LockAsync(OperationContext ctx, PlanDocument plan, Func<string, Guid> idOf, CancellationToken ct,
        IEnumerable<Guid>? keyless = null, Guid? changeset = null, IEnumerable<Guid>? also = null)
    {
        // The steps' placement locks come as each step places a page, after the steps before it wrote.
        ctx.PlacesInSteps = true;
        // The entries keyless create steps make (their ids are made before this, KeylessIds) are written too; so are
        // any the caller names (sync's entries leaving its changeset).
        var ids = CreateIds(plan, idOf);
        ids.UnionWith(keyless ?? []);
        ids.UnionWith(also ?? []);
        foreach (var step in plan.Steps)
        {
            if (step.Action != "create" && (step.Set ?? step.Move ?? step.Delete ?? step.Unpublish) is { } target)
            {
                ids.Add(Target(target, idOf));
            }
            if (step.Parent is { } parent && !(parent is JsonObject o && o.ContainsKey("path")))
            {
                ids.Add(Target(parent, idOf));
            }
        }
        IReadOnlyCollection<Guid> named = [.. ids];
        if (plan.Publish)
        {
            if (changeset is { } held)
            {
                var (entries, _) = await ctx.Content.ListChangesetEntriesAsync(held, null, int.MaxValue, ct).ConfigureAwait(false);
                ids.UnionWith(entries);
            }
            var existing = await ctx.Content.GetEntryHeadsAsync([.. ids], ct).ConfigureAwait(false);
            if (existing.Count > 0)
            {
                // Every stored descendant of a tree page the publish may move or take live, in one read; a page that isn't
                // placed, or isn't a tree page, has none.
                var parents = new SortedSet<Guid>(ids);
                foreach (var row in await ctx.Content.GetVisibilityTreeAsync([.. ids], ct).ConfigureAwait(false))
                {
                    parents.Add(row.EntryId);
                }
                // Drafted pages below any of them (a move or a visibility change re-projects them), and drafted entries of a
                // type whose route hangs off a reference anchor (a moved anchor re-projects them).
                parents.UnionWith(await ctx.Content.GetDraftedChildrenAsync([.. parents], ct).ConfigureAwait(false));
                var anchored = ctx.Schema.Types.Where(t => t.Route?.AnchorKey is not null).Select(t => t.Key).ToList();
                if (anchored.Count > 0)
                {
                    parents.UnionWith(await ctx.Content.GetDraftedEntriesAsync(null, anchored, ct).ConfigureAwait(false));
                }
                ids.UnionWith(parents);
            }
        }
        if (also is not null)
        {
            ids.UnionWith(also);
        }
        await ctx.Content.LockEntriesAsync([.. ids], ct).ConfigureAwait(false);
        return named;
    }

    /// <summary>
    /// The entries the plan creates or upserts by id: its create steps' ids and the asset entries of its <c>$asset</c>
    /// values. With <paramref name="skipUnresolved"/>, what can't be worked out (a key without a namespace, a malformed
    /// <c>$asset</c>) is skipped instead of thrown: a plan check reports those as problems itself.
    /// </summary>
    internal static SortedSet<Guid> CreateIds(PlanDocument plan, Func<string, Guid> idOf, bool skipUnresolved = false)
    {
        var ids = new SortedSet<Guid>();
        foreach (var step in plan.Steps)
        {
            if (step.Action == "create")
            {
                Guid? id = step.Id;
                if (id is null && step.Key is { } key)
                {
                    try
                    {
                        id = idOf(key);
                    }
                    catch (ProblemException) when (skipUnresolved)
                    {
                    }
                }
                if (id is { } value)
                {
                    ids.Add(value);
                }
            }
            if (skipUnresolved)
            {
                foreach (var (asset, _) in AssetValuesAt(step.Fields, ""))
                {
                    try
                    {
                        ids.Add(AssetId(asset.Sha256, idOf));
                    }
                    catch (ProblemException)
                    {
                    }
                }
            }
            else
            {
                foreach (var asset in AssetValues(step.Fields))
                {
                    ids.Add(AssetId(asset.Sha256, idOf));
                }
            }
        }
        return ids;
    }

    /// <summary>An asset a plan names with <c>$asset</c>: the blob, the file name, the asset type (null: by the blob's kind), and the asset's other fields.</summary>
    internal sealed record AssetValue(JsonObject Node, string Sha256, string? Name, string? Type, JsonObject Fields);

    /// <summary>The asset type a <c>$asset</c> names, checked to be an asset type of the model.</summary>
    internal static ContentTypeSchema CheckAssetType(ContentSchema schema, string type) =>
        schema.FindType(type) is { Manifest.AssetKind: not null } found
            ? found
            : throw Fail.Usage(UsageReason.UnknownType, $"'$asset' needs an asset type; '{type}' isn't one in this model.", "Name it with \"type\": \"image\" (an [Asset] type key).");

    /// <summary>
    /// <c>{ "$asset": { "sha256": "…", "name": "hero.jpg" }, "alt": "…", "type"?: "image" }</c> (or <c>"$asset": "&lt;sha256&gt;"</c>)
    /// anywhere in field values (08 plans): the CLI uploads the file a plan names (<c>"$asset": "@files/hero.jpg"</c>)
    /// and sends its SHA-256 instead.
    /// </summary>
    internal static IEnumerable<AssetValue> AssetValues(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o when o.ContainsKey("$asset"):
                var spec = o["$asset"];
                string sha;
                string? name = null;
                if (spec is JsonValue v && TryString(v, out var text))
                {
                    if (text.StartsWith('@'))
                    {
                        throw Fail.Usage(UsageReason.NotSupported,
                            $"'$asset: {text}' names a file, which the CLI's plan apply uploads; the API takes the uploaded blob's sha256.",
                            "Apply the plan with aronia apply, or upload the file (POST /uploads) and write { \"$asset\": { \"sha256\": \"…\" } }.");
                    }
                    sha = text;
                }
                else if (spec is JsonObject b && b["sha256"] is { } shaNode && TryString(shaNode, out var hash))
                {
                    sha = hash;
                    if (b["name"] is { } nameNode)
                    {
                        if (!TryString(nameNode, out var parsedName))
                        {
                            throw BadAsset();
                        }
                        name = parsedName;
                    }
                }
                else
                {
                    throw BadAsset();
                }
                string? type = null;
                if (o["type"] is { } typeNode)
                {
                    if (!TryString(typeNode, out var parsedType))
                    {
                        throw BadAsset();
                    }
                    type = parsedType;
                }
                sha = sha.ToLowerInvariant();
                if (sha.Length != 64 || !sha.All(char.IsAsciiHexDigit))
                {
                    throw Fail.Usage(UsageReason.BadInput, $"'$asset' names '{sha}', which isn't a SHA-256 (64 hex characters).");
                }
                var fields = new JsonObject();
                foreach (var (key, value) in o.Where(p => p.Key is not ("$asset" or "type")))
                {
                    fields[key] = value?.DeepClone();
                }
                yield return new AssetValue(o, sha, name, type, fields);
                break;
            case JsonObject o:
                foreach (var (_, value) in o)
                {
                    foreach (var asset in AssetValues(value))
                    {
                        yield return asset;
                    }
                }
                break;
            case JsonArray a:
                foreach (var item in a)
                {
                    foreach (var asset in AssetValues(item))
                    {
                        yield return asset;
                    }
                }
                break;
        }
    }

    private static ProblemException BadAsset() =>
        Fail.Usage(UsageReason.BadInput, "'$asset' is an uploaded blob: { \"sha256\": \"…\", \"name\": \"hero.jpg\" } (or the sha256 alone).");

    internal static Guid AssetId(string sha256, Func<string, Guid> idOf) => idOf("asset:" + sha256);

    /// <summary>
    /// Upserts each <c>$asset</c> value's asset entry (one per blob, deterministic id) and puts a reference in its place.
    /// An update decides by the entry's own type: it leaves out each field a later value sets too and uses the last name.
    /// </summary>
    private static async ValueTask<JsonNode?> ExpandAssetsAsync(OperationContext ctx, JsonObject fields, int stepIndex, string? locale, Guid changeset,
        Func<string, Guid> idOf, PlanNames names, AssetIndex assets, CancellationToken ct)
    {
        if (!AssetValues(fields).Any())
        {
            return fields;
        }
        var defaultLocale = EntryLoader.DefaultLocale(ctx.Schema, null);
        var copy = (JsonObject)fields.DeepClone();
        var replacements = new Dictionary<JsonObject, Guid>(ReferenceEqualityComparer.Instance);
        var ordinals = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var asset in AssetValues(copy))
        {
            var ordinal = ordinals.GetValueOrDefault(asset.Sha256);
            ordinals[asset.Sha256] = ordinal + 1;
            var occurrence = assets.At(stepIndex, asset.Sha256, ordinal);
            var blob = await ctx.Platform.GetBlobAsync(asset.Sha256, ct).ConfigureAwait(false)
                ?? throw Fail.NotFound(NotFoundReason.Blob, $"'$asset' names the blob {asset.Sha256[..12]}…, which isn't uploaded.", "Upload the file first (aronia apply uploads the files a plan names).");
            var type = asset.Type ?? Media.MediaTypes.Category(blob.MediaType);
            var assetType = CheckAssetType(ctx.Schema, type);
            var id = AssetId(asset.Sha256, idOf);
            var existing = await ExistingAsync(ctx, id, changeset, ct).ConfigureAwait(false);
            var entryType = existing is null ? assetType : ctx.Schema.FindTypeOrAlias(existing.Type) ?? assetType;
            var last = existing is not null && occurrence is not null ? assets.LastSetters(asset.Sha256, entryType, defaultLocale) : null;
            var assetFields = new JsonObject();
            foreach (var (key, value) in asset.Fields)
            {
                if (last is not null && occurrence is { } at && EntryWrites.TopField(key) != "blob")
                {
                    var canonical = CanonicalAssetField(entryType, key);
                    var field = entryType.FindField(EntryWrites.TopField(canonical));
                    var fieldLocale = entryType.HasVariants && field?.Localized == true ? locale ?? defaultLocale : null;
                    if (last.TryGetValue((canonical, fieldLocale), out var later) && later > at.Position)
                    {
                        continue;
                    }
                }
                assetFields[key] = TakesKeys(entryType, key) ? ResolveKeys(value, idOf, names, key) : value?.DeepClone();
            }
            assetFields["blob"] = new JsonObject
            {
                ["sha256"] = asset.Sha256,
                ["name"] = existing is not null && occurrence is not null ? assets.LastName(asset.Sha256) : asset.Name,
            };
            if (existing is null)
            {
                await ctx.StepAsync(new CreateEntryHandler(), new CreateEntry { Type = type, Id = id, Fields = assetFields, Locale = locale, Changeset = changeset }, ct).ConfigureAwait(false);
            }
            else
            {
                await UpdateAsync(ctx, id, locale, assetFields, changeset, _ => { }, ct).ConfigureAwait(false);
            }
            replacements[asset.Node] = id;
        }
        return Replace(copy);

        JsonNode? Replace(JsonNode? node) => node switch
        {
            JsonObject o when replacements.TryGetValue(o, out var id) => JsonValue.Create(id.ToString()),
            JsonObject o => new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, Replace(p.Value)))),
            JsonArray a => new JsonArray([.. a.Select(Replace)]),
            _ => node?.DeepClone(),
        };
    }

    /// <summary>
    /// The plan's <c>$asset</c> values for each file used more than once, in plan order, and what later values set.
    /// </summary>
    internal sealed class AssetIndex(Dictionary<string, List<AssetOccurrence>> bySha, Dictionary<(int Step, string Sha, int Ordinal), AssetOccurrence> byStep)
    {
        /// <summary>The last position of each field and locale for a repeated file, per schema type.</summary>
        private readonly Dictionary<(string Sha, ContentTypeSchema Type), Dictionary<(string Key, string? Locale), int>> _last = [];

        /// <summary>Each repeated file's values in plan order, by SHA-256.</summary>
        public IEnumerable<KeyValuePair<string, List<AssetOccurrence>>> Repeated => bySha;

        /// <summary>The occurrence at a step's <c>$asset</c> ordinal for a file, or null when the file is used once.</summary>
        public AssetOccurrence? At(int step, string sha, int ordinal) => byStep.GetValueOrDefault((step, sha, ordinal));

        /// <summary>The last value's file name for a repeated file.</summary>
        public string? LastName(string sha) => bySha[sha][^1].Value.Name;

        /// <summary>The last position each field and locale of a repeated file is set at, per the given schema type.</summary>
        public Dictionary<(string Key, string? Locale), int> LastSetters(string sha, ContentTypeSchema type, string defaultLocale)
        {
            if (_last.TryGetValue((sha, type), out var found))
            {
                return found;
            }
            var last = new Dictionary<(string Key, string? Locale), int>();
            foreach (var occurrence in bySha[sha])
            {
                foreach (var key in occurrence.Value.Fields.Select(p => CanonicalAssetField(type, p.Key)).Where(k => EntryWrites.TopField(k) != "blob"))
                {
                    var field = type.FindField(EntryWrites.TopField(key));
                    last[(key, type.HasVariants && field?.Localized == true ? occurrence.Locale ?? defaultLocale : null)] = occurrence.Position;
                }
            }
            _last[(sha, type)] = last;
            return last;
        }

        /// <summary>Indexes a plan's repeated <c>$asset</c> values by file and by step ordinal.</summary>
        public static AssetIndex Build(PlanDocument plan)
        {
            var bySha = new Dictionary<string, List<AssetOccurrence>>(StringComparer.Ordinal);
            var ordinals = new Dictionary<(int Step, string Sha), int>();
            for (var i = 0; i < plan.Steps.Count; i++)
            {
                if (plan.Steps[i].Fields is not { } fields)
                {
                    continue;
                }
                foreach (var (value, path) in AssetValuesAt(fields, $"/steps/{i}/fields"))
                {
                    var ordinal = ordinals.GetValueOrDefault((i, value.Sha256));
                    ordinals[(i, value.Sha256)] = ordinal + 1;
                    if (!bySha.TryGetValue(value.Sha256, out var values))
                    {
                        bySha[value.Sha256] = values = [];
                    }
                    values.Add(new AssetOccurrence(i, path, plan.Steps[i].Locale, value, ordinal, values.Count));
                }
            }
            foreach (var single in bySha.Where(p => p.Value.Count < 2).Select(p => p.Key).ToList())
            {
                bySha.Remove(single);
            }
            return new AssetIndex(bySha, bySha.Values.SelectMany(v => v).ToDictionary(o => (o.Step, o.Value.Sha256, o.Ordinal)));
        }
    }

    /// <summary>The asset type of each repeated file, in bulk, for the conflict warning.</summary>
    /// <remarks>
    /// The entry's type when it exists in the plan's changeset or published, else the type its first value names, else
    /// the uploaded blob's kind. A file whose type can't be known is left out. With <c>stored</c> false it reads no
    /// entry heads (a plan checked as if the database were empty); blobs are still read.
    /// </remarks>
    internal static async ValueTask<IReadOnlyDictionary<string, ContentTypeSchema>> ResolveAssetTypesAsync(
        OperationContext ctx, PlanNames names, AssetIndex index, Guid? layer, CancellationToken ct, bool stored = true)
    {
        var types = new Dictionary<string, ContentTypeSchema>(StringComparer.Ordinal);
        if (!index.Repeated.Any())
        {
            return types;
        }
        var ids = new Dictionary<Guid, string>();
        foreach (var (sha, _) in index.Repeated)
        {
            if (names.TryIdOf("asset:" + sha) is { } id)
            {
                ids[id] = sha;
            }
        }
        var heads = !stored || ids.Count == 0
            ? new Dictionary<Guid, EntryHead>()
            : await ctx.Content.GetEntryHeadsAsync([.. ids.Keys], ct).ConfigureAwait(false);
        var blobs = new List<string>();
        foreach (var (sha, values) in index.Repeated)
        {
            if (names.TryIdOf("asset:" + sha) is { } id && heads.TryGetValue(id, out var head)
                && (head.CreatedIn is null || head.CreatedIn == layer)
                && ctx.Schema.FindTypeOrAlias(head.Type) is { Manifest.AssetKind: not null } existingType)
            {
                types[sha] = existingType;
                continue;
            }
            var first = values[0].Value;
            if (first.Type is not null)
            {
                if (ctx.Schema.FindTypeOrAlias(first.Type) is { Manifest.AssetKind: not null } namedType)
                {
                    types[sha] = namedType;
                }
                continue;
            }
            blobs.Add(sha);
        }
        if (blobs.Count > 0)
        {
            foreach (var blob in await ctx.Platform.GetBlobsForReadAsync(blobs, ct).ConfigureAwait(false))
            {
                if (ctx.Schema.FindType(Media.MediaTypes.Category(blob.MediaType)) is { Manifest.AssetKind: not null } blobType)
                {
                    types[blob.Sha256] = blobType;
                }
            }
        }
        return types;
    }

    /// <summary>
    /// A field key with a renamed field's earlier key replaced by its current key, as <c>Drafts.Prepare</c> resolves a
    /// path: a computed value's whole key is no field's, while a path further in by an earlier key is the renamed field's.
    /// </summary>
    internal static string CanonicalAssetField(ContentTypeSchema type, string key)
    {
        if (UpdateEntryHandler.FieldOf(type, key) is not { } field)
        {
            return key;
        }
        var head = EntryWrites.TopField(key);
        return field.Key + key[head.Length..];
    }

    /// <summary>One <c>$asset</c> value in a plan, with the step, path, locale and ordinal it appears at.</summary>
    internal sealed record AssetOccurrence(int Step, string Path, string? Locale, AssetValue Value, int Ordinal, int Position);

    /// <summary>One file's <c>$asset</c> values that disagree about a field a later one overrides, with the warning to show.</summary>
    internal sealed record AssetConflict(int Step, string Path, string Message);

    /// <summary>The warning code for differing <c>$asset</c> values of one file.</summary>
    internal const string AssetConflictCode = "assetValueConflict";

    /// <summary>Yields the <c>$asset</c> values under a step's fields with each value's pointer; a malformed value is skipped so it doesn't hide later ones of the same step.</summary>
    private static IEnumerable<(AssetValue Value, string Path)> AssetValuesAt(JsonNode? node, string path)
    {
        if (node is JsonObject asset && asset.ContainsKey("$asset"))
        {
            AssetValue[] found;
            try
            {
                found = [.. AssetValues(asset)];
            }
            catch (ProblemException)
            {
                yield break;
            }
            foreach (var value in found)
            {
                yield return (value, path);
            }
            yield break;
        }
        if (node is JsonObject o)
        {
            foreach (var (key, item) in o)
            {
                foreach (var found in AssetValuesAt(item, path + "/" + InputBinding.Segment(key)))
                {
                    yield return found;
                }
            }
        }
        else if (node is JsonArray a)
        {
            for (var i = 0; i < a.Count; i++)
            {
                foreach (var found in AssetValuesAt(a[i], path + "/" + i))
                {
                    yield return found;
                }
            }
        }
    }

    /// <summary>
    /// Once per file: its <c>$asset</c> values disagree in a field a later one overrides, naming the fields and a
    /// differing pair's paths. Values are compared after <c>$key</c> is resolved, as they are written.
    /// </summary>
    internal static IReadOnlyList<AssetConflict> AssetConflicts(AssetIndex index, IReadOnlyDictionary<string, ContentTypeSchema> types, PlanNames names, ContentSchema schema)
    {
        var conflicts = new List<AssetConflict>();
        var defaultLocale = EntryLoader.DefaultLocale(schema, null);
        Guid IdOf(string key) => names.IdOf(key);
        foreach (var (sha, values) in index.Repeated)
        {
            if (!types.TryGetValue(sha, out var type))
            {
                continue;
            }
            JsonNode? Written(JsonNode? value, string key)
            {
                if (!TakesKeys(type, key))
                {
                    return value?.DeepClone();
                }
                try
                {
                    return ResolveKeys(value, IdOf, names, key);
                }
                catch (ProblemException)
                {
                    // The check reports, and applying refuses, a key or directive that can't be resolved.
                    return value?.DeepClone();
                }
            }
            var sets = new List<(AssetOccurrence At, string Key, string? Locale, JsonNode? Value)>();
            var last = new Dictionary<(string Key, string? Locale), (AssetOccurrence At, JsonNode? Value)>();
            foreach (var occurrence in values)
            {
                foreach (var (raw, value) in occurrence.Value.Fields)
                {
                    var key = CanonicalAssetField(type, raw);
                    if (EntryWrites.TopField(key) == "blob")
                    {
                        continue;
                    }
                    var field = type.FindField(EntryWrites.TopField(key));
                    var locale = type.HasVariants && field?.Localized == true ? occurrence.Locale ?? defaultLocale : null;
                    var written = Written(value, raw);
                    sets.Add((occurrence, key, locale, written));
                    last[(key, locale)] = (occurrence, written);
                }
            }
            var disagreeing = new SortedSet<string>(StringComparer.Ordinal);
            var pairs = new Dictionary<string, (AssetOccurrence From, AssetOccurrence To)>();
            foreach (var set in sets)
            {
                var final = last[(set.Key, set.Locale)];
                if (final.At.Position == set.At.Position || JsonNode.DeepEquals(set.Value, final.Value))
                {
                    continue;
                }
                disagreeing.Add(set.Key);
                pairs.TryAdd(set.Key, (set.At, final.At));
            }
            if (disagreeing.Count == 0)
            {
                continue;
            }
            var conflicting = disagreeing.Min!;
            var (from, to) = pairs[conflicting];
            var label = values.Select(v => v.Value.Name).LastOrDefault(n => n is not null) ?? $"{sha[..12]}…";
            conflicts.Add(new AssetConflict(to.Step, to.Path,
                $"The $asset values for the file '{label}' differ in {string.Join(", ", disagreeing.Select(f => $"'{f}'"))}: {from.Path} and {to.Path}. The last one counts."));
        }
        return conflicts;
    }

    /// <summary>The <c>assetValueConflict</c> warnings for a plan's repeated files, each once.</summary>
    internal static IReadOnlyList<WriteWarning> AssetConflictWarnings(AssetIndex index, IReadOnlyDictionary<string, ContentTypeSchema> types, PlanNames names, ContentSchema schema) =>
        [.. AssetConflicts(index, types, names, schema).Select(c => new WriteWarning(AssetConflictCode, c.Path, c.Message))];

    /// <summary>
    /// Whether <c>$key</c> (and the other directives of field values) are read in an asset's field: where a reference can
    /// go. A field that holds no reference keeps the object, so writing it refuses it.
    /// </summary>
    internal static bool TakesKeys(ContentTypeSchema type, string field) =>
        type.FindField(EntryWrites.TopField(field))?.Kind is not (FieldKind.Text or FieldKind.Number or FieldKind.Boolean or FieldKind.Date
            or FieldKind.Time or FieldKind.Instant or FieldKind.Slug or FieldKind.Decimal or FieldKind.Enum or FieldKind.Geo or FieldKind.Blob);

    private static async ValueTask<string> UpdateAsync(OperationContext ctx, Guid id, string? locale, JsonObject? fields, Guid changeset,
        Action<EntryWriteResult> written, CancellationToken ct)
    {
        if (fields is null || fields.Count == 0)
        {
            return "unchanged";
        }
        var updated = await ctx.StepAsync(new UpdateEntryHandler(), new UpdateEntry { Entry = new EntryRef(id), Locale = locale, Set = fields, Changeset = changeset }, ct)
            .ConfigureAwait(false);
        written(updated);
        return updated.Unchanged || updated.Changes.Count == 0 ? "unchanged" : "updated";
    }

    /// <summary>
    /// The last step that wrote each entry in each locale, so its final state's warnings are reported once, with the path of
    /// the step that left it so (a later step that fills a field leaves no warning).
    /// </summary>
    private sealed class PlanWarnings
    {
        private readonly Dictionary<(Guid Entry, string? Locale), (int Index, PlanStep Step)> _last = [];

        public void Wrote(Guid entry, string? locale, PlanStep step, int index) => _last[(entry, locale)] = (index, step);

        public async ValueTask<IReadOnlyList<WriteWarning>> FinishAsync(OperationContext ctx, Guid changesetId, PlanNames names, CancellationToken ct)
        {
            if (_last.Count == 0)
            {
                return [];
            }
            var ids = _last.Keys.Select(k => k.Entry).Distinct().ToList();
            var inputs = await ctx.Content.GetEntryInputsAsync(ids, ct).ConfigureAwait(false);
            var states = new List<(ContentTypeSchema Type, JsonObject Fields, int Index, PlanStep Step)>();
            foreach (var ((entry, locale), (index, step)) in _last.OrderBy(p => p.Value.Index))
            {
                if (!inputs.TryGetValue(entry, out var input))
                {
                    continue;
                }
                var loaded = EntryLoader.Load(ctx, input, changesetId);
                if (loaded.Entry.Lifecycle != "active")
                {
                    continue;
                }
                states.Add((loaded.Type, loaded.CurrentFields(locale), index, step));
            }
            var types = await EntryLoader.TargetTypesAsync(ctx, states.SelectMany(s => FieldValues.DoubtfulTargets(ctx.Schema, s.Type, s.Fields)), ct).ConfigureAwait(false);
            var result = new List<WriteWarning>();
            foreach (var (type, fields, index, step) in states)
            {
                string? name = null;
                foreach (var warning in EntryLoader.Warnings(ctx, type, fields, types))
                {
                    result.Add(warning with
                    {
                        Path = $"/steps/{index}{warning.Path}",
                        Message = $"{name ??= names.Describe(step, index)}: {warning.Message}",
                    });
                }
            }
            return result;
        }
    }

    /// <summary>A JSON string, or false for any other shape (never throws on a value of another kind).</summary>
    internal static bool TryString(JsonNode? node, out string value)
    {
        if (node is JsonValue json && json.GetValueKind() == System.Text.Json.JsonValueKind.String && json.TryGetValue<string>(out var text))
        {
            value = text;
            return true;
        }
        value = "";
        return false;
    }

    internal static bool TryId(JsonNode? node, out Guid id)
    {
        if (TryString(node, out var text))
        {
            return Guid.TryParse(text, out id);
        }
        id = default;
        return false;
    }

    private static ProblemException BadTarget(JsonNode node) =>
        Fail.Usage(UsageReason.BadRef, $"'{InputBinding.Shorten(node.ToJsonString())}' isn't a target: use {{ \"$key\": \"…\" }}, {{ \"id\": \"…\" }} or an id.");

    /// <summary>A step's target: <c>{ "$key": "…" }</c>, <c>{ "id": "…" }</c> or an id.</summary>
    internal static Guid Target(JsonNode node, Func<string, Guid> idOf) => node switch
    {
        JsonObject o when o["$key"] is { } keyNode && TryString(keyNode, out var key) => idOf(key),
        JsonObject o when o["$key"] is { } => throw BadTarget(node),
        JsonObject o when o["id"] is { } idNode && TryId(idNode, out var id) => id,
        JsonObject o when o["id"] is { } => throw BadTarget(node),
        JsonValue v when TryId(v, out var id) => id,
        _ => throw BadTarget(node),
    };

    /// <summary>
    /// A step's parent: a target, or <c>{ "path": "/en/news" }</c> (a page published at that path in the site given; with
    /// a host per locale, in <c>"locale"</c> beside the path, else in the locale that has a page there). Without one, as for a
    /// <c>create</c> step without a <c>site</c>, the first served site the actor reads. A site it doesn't read has no pages, as for paths in other operations' input.
    /// </summary>
    private static async ValueTask<Guid> ParentAsync(OperationContext ctx, PlanStep step, string? siteId, Func<string, Guid> idOf, CancellationToken ct)
    {
        if (step.Parent is JsonObject o && (string?)o["path"] is { } path)
        {
            var site = (siteId is not null ? ctx.Schema.FindSite(siteId) : null)
                ?? ctx.Registry.ServedSites.FirstOrDefault(s => ctx.Actor.ReadsSite(s.Id))
                ?? ctx.Registry.ServedSites.FirstOrDefault() ?? ctx.Schema.Sites[0];
            var normalized = RoutePaths.Normalize(path);
            var named = (string?)o["locale"];
            var holders = new List<Guid>();
            IEnumerable<string> locales = normalized is null || !ctx.Actor.ReadsSite(site.Id) ? []
                : named is not null && !site.PathsNameLocale ? [named] : site.LocalesOfPath(normalized);
            foreach (var locale in locales)
            {
                if ((await ctx.Content.FindRouteHoldersAsync(site.Id, locale, normalized!, ct).ConfigureAwait(false)).FirstOrDefault() is { } holder && !holders.Contains(holder.EntryId))
                {
                    holders.Add(holder.EntryId);
                }
            }
            return holders.Count switch
            {
                1 => holders[0],
                0 => throw Fail.NotFound(NotFoundReason.Route, $"No page is published at '{InputBinding.Shorten(path)}' in '{site.Id}'."),
                _ => throw Fail.Usage(UsageReason.BadRef, $"'{InputBinding.Shorten(path)}' is a page in several locales of '{site.Id}'.", "Name the locale beside the path: { path, locale }."),
            };
        }
        return Target(step.Parent!, idOf);
    }

    /// <summary>
    /// A <c>$markdown</c> value that names a file (08): <c>@</c>, then a path without whitespace ending in <c>.md</c> or
    /// <c>.markdown</c> (<c>@texts/hello.md</c>). Anything else is inline Markdown, so <c>@word</c> is text; Markdown that is
    /// exactly such a path is written <c>\@notes.md</c>. A file reference is relative to the plan's folder and never leaves
    /// it: see <see cref="IsEscapingFileReference"/>.
    /// </summary>
    internal static bool IsFileReference(string value) =>
        value.Length > 1 && value[0] == '@' && !value.Any(Markdown.IsSpace)
        && (value.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || value.EndsWith(".markdown", StringComparison.OrdinalIgnoreCase))
        && value.Length > (value.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? 4 : 10);

    /// <summary>A <c>$html</c> value that names a file: <c>@</c> and a path without whitespace ending in <c>.html</c> or <c>.htm</c>.</summary>
    internal static bool IsHtmlFileReference(string value) =>
        value.Length > 1 && value[0] == '@' && !value.Any(Markdown.IsSpace)
        && (value.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || value.EndsWith(".htm", StringComparison.OrdinalIgnoreCase))
        && value.Length > (value.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ? 5 : 4);

    /// <summary>
    /// A file reference whose path isn't relative to the plan's folder or leaves it: absolute (<c>@/x.md</c>,
    /// <c>@\x.md</c>), with a drive or scheme (<c>@C:x.md</c>), or with a <c>..</c> segment (<c>@../x.md</c>,
    /// <c>@a/../../x.md</c>). Such a value is refused wherever a plan is read, never read as a file or taken as text.
    /// </summary>
    internal static bool IsEscapingFileReference(string value) => IsFileReference(value) && Escapes(value);

    internal static bool IsEscapingHtmlFileReference(string value) => IsHtmlFileReference(value) && Escapes(value);

    private static bool Escapes(string value)
    {
        var path = value[1..];
        return path[0] is '/' or '\\' || path.Contains(':', StringComparison.Ordinal)
            || path.Split('/', '\\').Any(segment => segment == "..");
    }

    /// <summary>
    /// Replaces <c>{ "$key": "…" }</c> anywhere in field values with the entry's id, and passes <c>{ "$markdown": "…" }</c>
    /// (inline Markdown) on to the rich-text field; files (<c>@path</c>, <c>$asset</c>) are the CLI's to read, and a file
    /// reference that leaves the plan's folder is refused.
    /// </summary>
    internal static JsonNode? ResolveKeys(JsonNode? node, Func<string, Guid> idOf, PlanNames names, string? field, ICollection<string>? linkKeys = null)
    {
        switch (node)
        {
            case JsonObject o when ReferenceRules.Key(o) is { } key:
                return JsonValue.Create(idOf(key).ToString());
            case JsonObject o when o.Count == 1 && o["$markdown"] is JsonValue markdown && markdown.TryGetValue<string>(out var text) && (!IsFileReference(text) || Escapes(text)):
                if (IsEscapingFileReference(text))
                {
                    throw Fail.Usage(UsageReason.BadInput, $"The file reference '{InputBinding.Shorten(text)}' must be a relative path inside the plan's folder.",
                        "Write the path relative to the plan file, without '..', a leading '/' or a drive (texts/hello.md). For Markdown that is literally such a path, write \\@ instead of @.");
                }
                // Markdown for a rich-text field: the field's normaliser converts it (Aronia.Content.Markdown), its key
                // links (aronia:$routes) with the plan's keys (OperationContext.MarkdownKeys); one it can't resolve is refused here.
                _ = names.KeyLinks(text, field ?? "", linkKeys);
                names.Met(markdown);
                // The text itself: a copy of the input's value would be read from its JSON again.
                return new JsonObject { ["$markdown"] = text };
            case JsonObject o when o.Count == 1 && o["$html"] is JsonValue escapingHtml && escapingHtml.TryGetValue<string>(out var htmlPath) && IsEscapingHtmlFileReference(htmlPath):
                throw Fail.Usage(UsageReason.BadInput, $"The file reference '{InputBinding.Shorten(htmlPath)}' must be a relative path inside the plan's folder.",
                    "Write the path relative to the plan file, without '..', a leading '/' or a drive (texts/page.html).");
            case JsonObject o when o.Count == 1 && o["$html"] is JsonValue htmlText && htmlText.TryGetValue<string>(out var htmlSource) && !IsHtmlFileReference(htmlSource):
                // HTML for a rich-text field: the field's normaliser converts it (Aronia.Content.Html); links stay external.
                return o.DeepClone();
            case JsonObject o:
                if (ReferenceRules.ContainsKey(o))
                {
                    if (o.Count == 1)
                    {
                        throw Fail.Usage(UsageReason.BadRef, $"'{InputBinding.Shorten(o.ToJsonString())}' isn't a key reference: \"$key\" takes a plan key (a string).");
                    }
                    throw Fail.Usage(UsageReason.NotSupported, $"The plan directive '{ReferenceRules.KeyName}' isn't supported here (files, '@path', are read by the CLI's plan apply, M5).");
                }
                if (o.Select(p => p.Key).FirstOrDefault(k => k.StartsWith('$')) is { } directive)
                {
                    throw Fail.Usage(UsageReason.NotSupported, $"The plan directive '{InputBinding.Shorten(directive)}' isn't supported here (files, '@path', are read by the CLI's plan apply, M5).");
                }
                var copy = new JsonObject();
                foreach (var (k, v) in o)
                {
                    copy[k] = ResolveKeys(v, idOf, names, field ?? k, linkKeys);
                }
                return copy;
            case JsonArray a:
                return new JsonArray([.. a.Select(i => ResolveKeys(i, idOf, names, field, linkKeys))]);
            default:
                return node?.DeepClone();
        }
    }
}

/// <summary>
/// A content migration (docs/spec/04-schema.md#content-migrations): a deterministic change to every published entry of
/// a type, written into a named migration changeset through the typed plan builder, validated and published like any
/// other. Register it with <c>AddContentMigration&lt;T&gt;()</c>; run it with <c>migrations.run</c>.
/// </summary>
/// <summary>A plan's ids by key (UUIDv5 in its namespace), and the other way, so problems name keys as the plan does.</summary>
internal sealed partial class PlanNames
{
    private readonly PlanDocument _plan;
    private readonly Dictionary<Guid, string> _keys = [];
    private readonly Dictionary<string, Guid> _ids = new(StringComparer.Ordinal);

    /// <summary>The first create step of each entry the plan creates, once it is worked out (<c>PlanExecutor.CreateSteps</c>).</summary>
    public Dictionary<Guid, int>? Creates { get; set; }

    /// <summary>Keys whose create step names its entry's id too (an entry made elsewhere, kept under a key: 08).</summary>
    private readonly Dictionary<string, Guid> _explicit = new(StringComparer.Ordinal);

    public PlanNames(PlanDocument plan, bool throwOnDuplicate = true)
    {
        _plan = plan;
        for (var index = 0; index < plan.Steps.Count; index++)
        {
            var step = plan.Steps[index];
            if (step.Action == "create" && step is { Key: { } key, Id: { } id })
            {
                if (_explicit.TryGetValue(key, out var other) && other != id)
                {
                    var ex = Fail.Usage(UsageReason.BadInput, $"The plan gives the key '{key}' two ids ({other} and {id}).", "Give each key one id, or none.");
                    if (throwOnDuplicate)
                    {
                        throw ex;
                    }
                    Problem ??= ex;
                    DuplicateStep ??= index;
                    continue;
                }
                _explicit.TryAdd(key, id);
                _keys[id] = key;
            }
        }
    }

    /// <summary>The duplicate-key refusal (<c>null</c> unless made with <c>throwOnDuplicate: false</c>).</summary>
    public ProblemException? Problem { get; private set; }

    /// <summary>The step of the duplicate key that was refused.</summary>
    public int? DuplicateStep { get; private set; }

    /// <summary>The entries and keys each <c>$markdown</c> value's key links name, parsed once per apply (planning and the steps share it).</summary>
    private readonly Dictionary<string, (Guid[] Ids, string[] Keys)> _keyLinks = new(StringComparer.Ordinal);

    /// <summary>
    /// While applying: the Markdown parsed for key links, kept for the write of the same apply
    /// (<see cref="OperationContext.ParsedMarkdown"/>). Null when nothing writes yet (a plan check).
    /// </summary>
    public Dictionary<string, Aronia.Content.MarkdownResult>? ParsedMarkdown { get; set; }

    /// <summary>The Markdown whose key links wait for its step (null: none do), in the order of the steps.</summary>
    private List<(JsonValue Markdown, string Field, PlanStep Step, int Index)>? _putOff;

    /// <summary>The Markdown among them that its step has read.</summary>
    private readonly HashSet<JsonValue> _met = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Applying a whole plan: Markdown is parsed once its step is reached, so its document isn't kept while the others are written.
    /// What is refused stays what it is when every key link is read before the first step: a plan is one transaction, and a
    /// problem gives way to the first one of these (<see cref="PutOffProblem"/>).
    /// </summary>
    public void PutOffKeyLinks() => _putOff = [];

    /// <summary>Puts off one Markdown value's key links, when they may be.</summary>
    public bool PutOff(JsonValue markdown, string field, PlanStep step, int index)
    {
        _putOff?.Add((markdown, field, step, index));
        return _putOff is not null;
    }

    /// <summary>A step read this Markdown, and its key links with it.</summary>
    public void Met(JsonValue markdown)
    {
        if (_putOff is not null)
        {
            _met.Add(markdown);
        }
    }

    /// <summary>Reads the key links still put off: the problem of the first that can't be, as its step's.</summary>
    public ProblemException? PutOffProblem()
    {
        if (_putOff is not { } waiting)
        {
            return null;
        }
        _putOff = null;
        foreach (var (markdown, field, step, index) in waiting)
        {
            if (_met.Contains(markdown) || markdown.GetValue<string>() is var text && PlanExecutor.IsFileReference(text))
            {
                continue;
            }
            try
            {
                KeyLinks(text, field);
            }
            catch (ProblemException ex)
            {
                return Annotate(ex, step, index);
            }
        }
        return null;
    }

    [System.Text.RegularExpressions.GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex GuidPattern();

    /// <summary>Characters scanned by <see cref="DescribeIds"/> (a plan check's cost test counts it).</summary>
    internal long DescribeWork { get; private set; }

    /// <summary>
    /// The entries a <c>$markdown</c> value's key links (<c>[routes](aronia:$routes)</c>, with an optional anchor) name,
    /// by the same parser and keys the write converts it with (<see cref="OperationContext.MarkdownKeys"/>), so the two
    /// can't disagree. A key link that can't name a key (a key with a space or an invalid key character) is refused
    /// rather than kept as text. A key the plan doesn't create resolves like <c>$key</c> (UUIDv5 in its namespace), and
    /// the write refuses it unless that entry exists. Only Markdown with a <c>$</c> can hold one (escapes keep it; there
    /// are no entities).
    /// </summary>
    public IReadOnlyList<Guid> KeyLinks(string text, string field, ICollection<string>? keys = null)
    {
        if (!text.Contains('$', StringComparison.Ordinal))
        {
            return [];
        }
        if (_keyLinks.TryGetValue(text, out var known))
        {
            if (keys is not null)
            {
                foreach (var key in known.Keys)
                {
                    keys.Add(key);
                }
            }
            return known.Ids;
        }
        var ids = new List<Guid>();
        var found = new List<string>();
        MarkdownResult parsed;
        try
        {
            parsed = Markdown.ToRichText(text, int.MaxValue, key =>
            {
                var id = IdOf(key);
                ids.Add(id);
                found.Add(key);
                keys?.Add(key);
                return id;
            });
        }
        catch (MarkdownTooLargeException)
        {
            // The write refuses it, with the field named.
            return [];
        }
        if (parsed.Unsupported.Contains("keyLink"))
        {
            var place = parsed.Issues.FirstOrDefault(i => i.Kind == "keyLink") is { } issue ? $" at Markdown line {issue.Line}, column {issue.Column}" : "";
            throw Fail.Usage(UsageReason.BadInput, $"'{field}' has a key link{place} that can't name a key.",
                $"A key link is {Markdown.KeyLinkPrefix}<key> (with an optional #anchor), and its key has no whitespace, control characters, or any of #<>\\()[]`|. Link to such an entry by {Markdown.InternalLinkScheme}<id>.");
        }
        ParsedMarkdown?[text] = parsed;
        var cached = (ids.ToArray(), found.ToArray());
        _keyLinks[text] = cached;
        return cached.Item1;
    }

    public Guid IdOf(string key)
    {
        if (_ids.TryGetValue(key, out var known))
        {
            _keys[known] = key;
            return known;
        }
        var id = _explicit.TryGetValue(key, out var given) ? given
            : _plan.Namespace is { } ns ? DeterministicId.Create(ns, key)
            : throw Fail.Usage(UsageReason.BadInput, $"The plan refers to '{key}' by key but has no namespace.", "Give the plan a namespace (a UUID); ids are derived from it.");
        _ids[key] = id;
        _keys[id] = key;
        return id;
    }

    /// <summary><see cref="IdOf"/>, or null for a key the plan gives no way to an id for.</summary>
    public Guid? TryIdOf(string key) => _explicit.ContainsKey(key) || _plan.Namespace is not null ? IdOf(key) : null;

    /// <summary>
    /// The key the plan gives the entry a step changed: the step's own key, else its target's <c>$key</c>, else the key by
    /// which the plan names that id elsewhere. Null when the plan gives none.
    /// </summary>
    public string? KeyOf(PlanStep step, Guid entry)
    {
        if (step.Key is { } key)
        {
            return key;
        }
        if ((step.Set ?? step.Move ?? step.Delete ?? step.Unpublish) is JsonObject target
            && target["$key"] is { } keyNode && PlanExecutor.TryString(keyNode, out var named))
        {
            return named;
        }
        return _keys.TryGetValue(entry, out var known) ? known : null;
    }

    /// <summary>Replaces each id of the plan's keys in a message with <c>key (id)</c>, by looking up the ids in the text (never every key).</summary>
    public string DescribeIds(string text)
    {
        if (text.Length == 0)
        {
            return text;
        }
        DescribeWork += text.Length;
        return GuidPattern().Replace(text, match =>
            Guid.TryParse(match.Value, out var id) && _keys.TryGetValue(id, out var key) ? $"{PlanPath.Shorten(key, PlanStep.MaxKey)} ({match.Value})" : match.Value);
    }

    /// <summary>How a problem names the step: its action and its key or target (<c>set 'home'</c>).</summary>
    public string Describe(PlanStep step, int index)
    {
        var target = step.Key ?? (step.Set ?? step.Move ?? step.Delete ?? step.Unpublish) switch
        {
            JsonObject o when o["$key"] is { } keyNode && PlanExecutor.TryString(keyNode, out var key) => key,
            JsonObject o when PlanExecutor.TryId(o["id"], out var id) => Name(id),
            JsonValue v when PlanExecutor.TryId(v, out var id) => Name(id),
            _ => step.Id is { } id ? Name(id) : null,
        };
        // Shortened, and worked out once for all of a step's warnings: it can have one for each of its values.
        return $"Step {index} ({step.Action}{(target is null ? "" : $" '{PlanPath.Shorten(target, PlanStep.MaxKey)}'")})";
    }

    /// <summary>The problem with the step named, and every id of the plan's keys in it shown with its key; the first key link put off that can't be read comes before it.</summary>
    public ProblemException Annotate(ProblemException ex, PlanStep step, int index)
    {
        if (PutOffProblem() is { } first)
        {
            return first;
        }
        var detail = DescribeIds(ex.Problem.Detail ?? "");
        return new ProblemException(ex.Problem with { Detail = $"{Describe(step, index)}: {detail}" });
    }

    private string Name(Guid id) => _keys.TryGetValue(id, out var key) ? key : id.ToString();
}

public abstract class ContentMigration(string id)
{
    /// <summary>The migration's persistent id (<c>2027-03-split-author-name</c>).</summary>
    public string Id { get; } = id;

    internal abstract ValueTask<(IReadOnlyList<PlanStep> Steps, IReadOnlyList<PlanSkipped> Skipped)> PlanAsync(OperationContext ctx, CancellationToken ct);
}

/// <inheritdoc />
public abstract class ContentMigration<T>(string id) : ContentMigration(id) where T : class, IEntry
{
    /// <summary>
    /// Describes the change to one entry (in one locale, for a type with localized fields). A required field the entry
    /// has no value for (published before the field was added or became required) reads as null, or the default of a
    /// value type, so the migration can backfill it.
    /// </summary>
    public abstract void Migrate(T current, EntryPlan<T> plan);

    internal override async ValueTask<(IReadOnlyList<PlanStep> Steps, IReadOnlyList<PlanSkipped> Skipped)> PlanAsync(OperationContext ctx, CancellationToken ct)
    {
        var info = ctx.Registry.Model.Find<T>() ?? throw new InvalidOperationException($"{typeof(T).Name} isn't a content type of the model.");
        var type = ctx.Schema.FindType(info.Key)!;
        var steps = new List<PlanStep>();
        var skipped = new List<PlanSkipped>();
        for (Guid? after = null; ;)
        {
            var batch = await ctx.Content.GetEntryIdsAsync(type.Key, EntryScope.Live, after, 500, ct).ConfigureAwait(false);
            foreach (var id in batch)
            {
                var loaded = await EntryLoader.LoadAsync(ctx, new EntryRef(id), lockEntry: false, ct).ConfigureAwait(false);
                List<string?> locales = type.HasVariants
                    ? [.. loaded.Variants.Values.Where(v => v.Published is not null).Select(v => (string?)v.Locale).Order(StringComparer.Ordinal)]
                    : [null];
                var first = true;
                foreach (var locale in locales)
                {
                    T current;
                    try
                    {
                        using (Aronia.Serialization.FieldJson.Lenient())
                        {
                            current = info.FromFields(type.Upgrade(Publishing.PublishedValues(loaded, locale ?? "")));
                        }
                    }
                    catch (Exception ex) when (ex is System.Text.Json.JsonException or FormatException or InvalidOperationException)
                    {
                        // Published content the code's type can't hold at all: reported, never silently left out.
                        skipped.Add(new PlanSkipped(id, locale, $"Its published values can't be read as {typeof(T).Name}: {ex.Message}"));
                        continue;
                    }
                    var plan = new EntryPlan<T>(ctx.Registry.Model);
                    Migrate(current, plan);
                    // Invariant fields are set once (from the first locale); localized ones per locale.
                    var changes = new JsonObject();
                    foreach (var (key, value) in plan.Changes)
                    {
                        if (first || type.FindField(key) is { Localized: true })
                        {
                            changes[key] = value?.DeepClone();
                        }
                    }
                    first = false;
                    if (changes.Count > 0)
                    {
                        steps.Add(new PlanStep { Set = JsonValue.Create(id.ToString()), Locale = locale, Fields = changes });
                    }
                }
            }
            if (batch.Count < 500)
            {
                return (steps, skipped);
            }
            after = batch[^1];
        }
    }
}
