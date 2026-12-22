using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Aronia.Events;
using Aronia.Json;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Schema;

[Operation("schema.get", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "Read the content model's schema manifest, and whether this database has applied it.")]
[HttpEndpoint("GET", "schema")]
[OperationExample("The manifest", """{}""")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GetSchema : IOperation<SchemaResult>;

public sealed record SchemaResult(string Hash, bool Applied, string? AppliedHash, JsonNode Manifest);

[Operation("schema.plan", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "Diff the applied manifest against the code's manifest: the steps a schema apply would take, each classified as consumer-safe or breaking, destructive or not, with the stored entries it affects.")]
[HttpEndpoint("GET", "schema/plan")]
[OperationExample("What a schema apply would do", """{}""")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PlanSchema : IOperation<SchemaPlanResult>;

public sealed record SchemaPlanResult(SchemaPlan Plan, bool UpToDate)
{
    /// <summary>The plan's hash (from the applied manifest to the code's, and its steps): what an approval binds to and <c>schema.apply</c>'s <c>plan</c> names.</summary>
    public string? PlanHash { get; init; }

    /// <summary>Whether a person approved this plan (needed outside development for destructive steps).</summary>
    public bool Approved { get; init; }

    /// <summary>Where a person approves the plan in a browser (M8-C serves it), relative to the host.</summary>
    public string? ApprovalPath { get; init; }
}

[Operation("schema.approve", Effect = Effect.Write, Scope = Scopes.SchemaApply,
    Summary = "Approve the schema plan as it is now (bound to its hash): only a person, in a first-party session on the host's pages with a recent step-up; tokens with API scopes alone can't. Outside development, destructive steps apply only as an approved plan (schema.apply with plan and allowDestructive).")]
[HttpEndpoint("POST", "schema/plan/approve")]
[OperationExample("Approve the plan you reviewed", """{ "planHash": "sha256:9c0d" }""")]
[OperationReasons(ConflictReason.ContentChanged, RefusedReason.PersonRequired, RefusedReason.StepUpRequired)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ApproveSchemaPlan : IOperation<SchemaPlanResult>
{
    /// <summary>The plan hash the approver reviewed (from schema.plan).</summary>
    public required string PlanHash { get; init; }
}

[Operation("schema.apply", Effect = Effect.Write, Scope = Scopes.SchemaApply, Destructive = true,
    Summary = "Apply the schema plan: run its data actions (indexes, renamed type keys, recomputed routes, rebuilt documents, prunes) and record the code's manifest as applied. Unsupported steps are refused with the step named; destructive ones need allowDestructive and, outside development, a person's approval of the plan (schema.approve).")]
[HttpEndpoint("POST", "schema/apply")]
[OperationExample("Apply the plan that was reviewed", """{ "expectedHash": "sha256:4be1" }""")]
[OperationExample("Apply with prunes", """{ "allowDestructive": true }""")]
[OperationExample("Apply an approved plan with prunes", """{ "allowDestructive": true, "plan": "sha256:9c0d" }""")]
[OperationReasons(NeedsConfirmationReason.DestructiveSteps, ConflictReason.RevisionMismatch, ConflictReason.ApprovalStale, RefusedReason.ApprovalRequired, UsageReason.NotSupported,
    UnavailableReason.SchemaAhead)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ApplySchema : IOperation<SchemaApplyResult>
{
    /// <summary>The manifest hash the caller reviewed; the apply is refused if the code's manifest differs.</summary>
    public string? ExpectedHash { get; init; }

    /// <summary>
    /// Apply destructive steps (prunes) too. In development that is enough; elsewhere the plan must also be approved by a
    /// person (<c>schema.approve</c>, bound to its hash).
    /// </summary>
    public bool AllowDestructive { get; init; }

    /// <summary>The plan hash that was approved (<c>aronia schema apply --plan</c>): refused (<c>approvalStale</c>) when the plan is another now.</summary>
    public string? Plan { get; init; }
}

public sealed record SchemaApplyResult(bool Applied, int? Revision, string Hash, SchemaPlan Plan, bool DryRun);

internal sealed class GetSchemaHandler : IOperationHandler<GetSchema, SchemaResult>
{
    public async ValueTask<SchemaResult> Handle(GetSchema op, OperationContext ctx, CancellationToken ct)
    {
        var latest = await ctx.Session.Schema.GetLatestRevisionAsync(ct).ConfigureAwait(false);
        return new SchemaResult(ctx.Schema.Hash, latest?.Hash == ctx.Schema.Hash, latest?.Hash, JsonNode.Parse(ctx.Schema.Json)!);
    }
}

internal sealed class PlanSchemaHandler : IOperationHandler<PlanSchema, SchemaPlanResult>
{
    public async ValueTask<SchemaPlanResult> Handle(PlanSchema op, OperationContext ctx, CancellationToken ct) => await CurrentAsync(ctx, ct).ConfigureAwait(false);

    /// <summary>The plan from the applied manifest to the code's, analysed, with its hash and whether a person approved it.</summary>
    public static async ValueTask<SchemaPlanResult> CurrentAsync(OperationContext ctx, CancellationToken ct)
    {
        var latest = await ctx.Session.Schema.GetLatestRevisionAsync(ct).ConfigureAwait(false);
        var applied = latest is null ? null : ContentSchema.Parse(latest.ManifestJson);
        // Planned without a history of its own, as applying plans it: the steps, and the hash a person approves, are the same.
        var code = ContentSchema.Parse(ctx.Schema.Json);
        var bare = code;
        CompletedHistory? repairs = null;
        if (applied is not null)
        {
            // What is stored may be under keys the applied manifest no longer names: only its history does. The code reads it as it
            // will once the plan is applied (this plan's renames included), so the analysis finds what applying it finds.
            var (history, revisions, completed) = await SchemaHistories.LoadAsync(ctx.Session.Schema, latest, ct).ConfigureAwait(false);
            repairs = completed;
            applied.AttachHistory(new SchemaHistory(history, revisions));
            code = code.With(new SchemaHistory(SchemaHistory.Fold(history, applied, code, latest!.Number + 1), revisions));
        }
        var plan = SchemaPlanner.Plan(applied, bare);
        plan = await SchemaAnalysis.AnalyzeAsync(ctx, plan, applied, code, ct).ConfigureAwait(false);
        plan = await SchemaAnalysis.RepairIndexesAsync(ctx, plan, code, ct).ConfigureAwait(false);
        plan = SchemaRepair.Of(code, applied, repairs)?.AddTo(plan) ?? plan;
        var hash = SchemaRules.PlanHash(plan);
        return new SchemaPlanResult(plan, plan.IsEmpty)
        {
            PlanHash = hash,
            Approved = await ctx.Session.Schema.GetSchemaApprovalAsync(hash, ct).ConfigureAwait(false) is not null,
            ApprovalPath = SchemaRules.ApprovalPath(hash),
        };
    }
}

internal sealed class ApproveSchemaPlanHandler : IOperationHandler<ApproveSchemaPlan, SchemaPlanResult>
{
    public async ValueTask<SchemaPlanResult> Handle(ApproveSchemaPlan op, OperationContext ctx, CancellationToken ct)
    {
        var method = await Changesets.ChangesetReviews.RequirePersonAsync(ctx, SchemaRules.ApprovalPath(op.PlanHash), ct).ConfigureAwait(false);
        await ctx.Session.Schema.AcquireSchemaLockAsync(null, ct).ConfigureAwait(false);
        var current = await PlanSchemaHandler.CurrentAsync(ctx, ct).ConfigureAwait(false);
        if (current.PlanHash != op.PlanHash)
        {
            throw Fail.Conflict(ConflictReason.ContentChanged, $"The schema plan changed since you reviewed it (its hash is now {current.PlanHash}).",
                "Review the plan again (schema.plan), then approve its current hash.", extensions: new JsonObject { ["planHash"] = current.PlanHash });
        }
        await ctx.Session.Schema.PutSchemaApprovalAsync(new SchemaApprovalRow(op.PlanHash, current.Plan.FromHash, current.Plan.ToHash, ctx.Actor, method, ctx.Now), ct)
            .ConfigureAwait(false);
        ctx.Emit(EventTypes.SchemaPlanApproved, null, new SchemaPlanApprovedPayload(op.PlanHash, current.Plan.FromHash, current.Plan.ToHash, method),
            AroniaJson.Context.SchemaPlanApprovedPayload);
        return current with { Approved = true };
    }
}

/// <summary><c>schema.planApproved</c>: which plan (by hash, from and to which manifests) and how the approver stepped up.</summary>
public sealed record SchemaPlanApprovedPayload(string PlanHash, string? FromHash, string ToHash, string Method);

internal sealed partial class ApplySchemaHandler(ISchemaPolicy policy, Tokens.TokenAuthenticator tokens, ILogger<ApplySchemaHandler>? logger = null) : IOperationHandler<ApplySchema, SchemaApplyResult>
{
    public async ValueTask<SchemaApplyResult> Handle(ApplySchema op, OperationContext ctx, CancellationToken ct)
    {
        // A copy: the key history and a plan's renames are attached to it, while others go on reading with the schema in the registry.
        var code = ContentSchema.Parse(ctx.Schema.Json);
        ctx.Schema = code;
        if (op.ExpectedHash is { } expected && expected != code.Hash)
        {
            throw Fail.Conflict(ConflictReason.RevisionMismatch,
                $"The plan was reviewed for manifest {expected}, but the code's manifest is {code.Hash}.",
                "Review the plan again (schema.plan), then apply it with the new hash.");
        }

        await ctx.Session.Schema.AcquireSchemaLockAsync(() => { if (logger is not null) { LogWaiting(logger); } }, ct).ConfigureAwait(false);
        var latest = await ctx.Session.Schema.GetLatestRevisionAsync(ct).ConfigureAwait(false);
        var applied = latest is null ? null : ContentSchema.Parse(latest.ManifestJson);
        // Reads go through the key history of the applied revisions, whatever happens next (a pending plan included), and so does the plan.
        var (history, revisions, completed) = await SchemaHistories.LoadAsync(ctx.Session.Schema, latest, ct).ConfigureAwait(false);
        var appliedHistory = new SchemaHistory(history, revisions);
        applied?.AttachHistory(appliedHistory);
        var plan = SchemaPlanner.Plan(applied, code);
        code.AttachHistory(appliedHistory);
        if (applied is not null && latest!.Hash != code.Hash && !ctx.DryRun && ctx.Registry.IsPending)
        {
            // Until this plan applies, the Query API reads with the manifest the stored documents were written under.
            ctx.Registry.Set(new SchemaView(ctx.Schema.With(appliedHistory)) { Stored = applied, Latest = latest.Hash });
        }

        if (latest is not null && latest.Hash == code.Hash)
        {
            // Indexes that went missing (or are left over) are repaired; nothing else changes.
            var repair = await SchemaAnalysis.RepairIndexesAsync(ctx, plan with { Steps = [] }, code, ct).ConfigureAwait(false);
            var reused = SchemaRepair.Of(code, applied, completed);
            var changed = await SchemaApplication.ApplyAsync(ctx, repair, ct, repair: reused, repairing: Repairing(ctx)).ConfigureAwait(false);
            repair = reused?.AddTo(repair) ?? repair;
            if (completed is not null)
            {
                // The history an earlier version of Aronia wrote, with what was misread by it put right: once.
                await ctx.Session.Schema.SetHistoryAsync(latest.Id, appliedHistory.Serialize(), ct).ConfigureAwait(false);
                if (changed.Count > 0)
                {
                    ctx.Emit(EventTypes.SchemaApplied, null, new SchemaAppliedPayload(latest.Number, code.Hash, code.Hash, repair.Steps), AroniaJson.Context.SchemaAppliedPayload, changed);
                }
            }
            await SyncSitesAsync(ctx, code, ct).ConfigureAwait(false);
            ctx.OnCommitted(() => ctx.Registry.Set(new SchemaView(code) { IsApplied = true, Latest = code.Hash }));
            return new SchemaApplyResult(false, latest.Number, code.Hash, plan with { Steps = [] }, ctx.DryRun);
        }

        if (latest is not null && applied is not null && await ctx.Session.Schema.HasRevisionAsync(code.Hash, ct).ConfigureAwait(false))
        {
            // This code is an ancestor of the applied manifest: an older replica in a rolling deploy. It may run only
            // when every change since its manifest is expand-compatible, so it can't misread or erase newer data.
            var since = SchemaPlanner.Plan(code, applied);
            var incompatible = SchemaPlanner.Incompatible(since, applied, code);
            if (incompatible.Count > 0)
            {
                throw Fail.Unavailable(UnavailableReason.SchemaAhead,
                    $"This host's content model ({code.Hash}) is older than the schema the database has applied ({latest.Hash}), " +
                    "and the changes since aren't safe to run beside: " + string.Join("; ", incompatible) + ".",
                    "Deploy the newer model. An older replica may run beside a newer one only while the changes between them are added types and fields, " +
                    "renames of a type's or component's fields, retirements, localized fields and added indexes.");
            }
            code.Follow(applied, since);
            ctx.OnCommitted(() => ctx.Registry.Set(new SchemaView(code) { Stored = applied, IsApplied = true, AppliedHash = latest.Hash, Latest = latest.Hash }));
            return new SchemaApplyResult(false, latest.Number, code.Hash, since with { Steps = [] }, ctx.DryRun);
        }

        var number = (latest?.Number ?? 0) + 1;
        var folded = SchemaHistory.Fold(history, applied, code, number);
        var nextRevisions = new Dictionary<string, int>(revisions, StringComparer.Ordinal);
        nextRevisions.TryAdd(code.Hash, number);
        return await ApplyPlanAsync(ctx, op, code, applied, plan, new SchemaHistory(folded, nextRevisions), number, completed, ct).ConfigureAwait(false);
    }

    private async ValueTask<SchemaApplyResult> ApplyPlanAsync(OperationContext ctx, ApplySchema op, ContentSchema code, ContentSchema? applied,
        SchemaPlan plan, SchemaHistory history, int number, CompletedHistory? completed, CancellationToken ct)
    {
        // The analysis reads stored content, and the actions write it: both hold the publish lock, so no publish can
        // make a check stale between them (a type being retired gaining a live entry, a duplicate appearing).
        if (completed is not null || plan.Steps.Any(s => s.Check != SchemaCheck.None || s.Actions.Any(a => a.Kind is not (SchemaActionKind.CreateIndex or SchemaActionKind.DropIndex))))
        {
            await ctx.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
        }
        // The plan's renames and prunes are read through while it is analysed and applied.
        code.AttachHistory(history);
        plan = await SchemaAnalysis.AnalyzeAsync(ctx, plan, applied, code, ct).ConfigureAwait(false);
        plan = await SchemaAnalysis.RepairIndexesAsync(ctx, plan, code, ct).ConfigureAwait(false);
        var (own, repair) = (plan, SchemaRepair.Of(code, applied, completed));
        plan = repair?.AddTo(plan) ?? plan;
        var blocked = plan.Steps.Where(s => !s.Supported).ToList();
        if (blocked.Count > 0)
        {
            throw Fail.Usage(UsageReason.NotSupported,
                "The schema plan has steps that can't be applied: " + string.Join("; ", blocked.Select(s => s.Description)) + ".",
                "Revert those model changes, or follow expand/contract: add the new field or type, migrate the content with a content migration, then retire the old one.",
                [.. blocked.Select(s => new ProblemError($"/plan/steps/{SchemaRules.IndexOf(plan.Steps, s)}", "notSupported", s.Description))]);
        }
        // A confirm token binds to the plan the dry run showed.
        ctx.Observe("schema.plan", JsonSerializer.Serialize(SchemaRules.Bound(plan), AroniaJson.Context.SchemaPlan));
        await SchemaRules.CheckDestructiveAsync(ctx, policy, plan, op.AllowDestructive, op.Plan, ct).ConfigureAwait(false);
        var tags = await SchemaApplication.ApplyAsync(ctx, own, ct, applied, tokens, repair, Repairing(ctx)).ConfigureAwait(false);

        await ctx.Session.Schema.InsertRevisionAsync(new SchemaRevisionRow(
            ctx.NewId(), number, code.Hash, code.Json,
            JsonSerializer.Serialize(plan, AroniaJson.Context.SchemaPlan),
            ctx.Now, ctx.Actor.ToRef()) { HistoryJson = history.Serialize() }, ct).ConfigureAwait(false);
        await SyncSitesAsync(ctx, code, ct).ConfigureAwait(false);

        ctx.Emit(EventTypes.SchemaApplied, null, new SchemaAppliedPayload(number, plan.FromHash, plan.ToHash, plan.Steps), AroniaJson.Context.SchemaAppliedPayload, tags);
        ctx.OnCommitted(() => ctx.Registry.Set(new SchemaView(code) { IsApplied = true, Latest = code.Hash }));
        return new SchemaApplyResult(true, number, code.Hash, plan, ctx.DryRun);
    }

    private Action<int, int>? Repairing(OperationContext ctx) => logger is null || ctx.DryRun ? null : (entries, types) => LogRepairing(logger, entries, types);

    [LoggerMessage(Level = LogLevel.Information, Message = "Waiting for the schema lock: another host (or a schema.apply) is applying a schema plan, or putting right values an earlier version of Aronia misread. This one goes on when it is done, however long it takes")]
    private static partial void LogWaiting(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Writing the drafts, documents and references of {Entries} entries again, of {Types} type(s): they hold values under a key another field has taken since, which an earlier version of Aronia read as that field's. Nothing is published until it is done")]
    private static partial void LogRepairing(ILogger logger, int entries, int types);

    private static async ValueTask SyncSitesAsync(OperationContext ctx, ContentSchema code, CancellationToken ct)
    {
        await ctx.Session.Schema.UpsertSitesAsync(
            [.. code.Sites.Select((s, i) => new SiteRow(s.Id, string.Join(",", s.Locales) + "|" + s.UrlStrategy, ctx.Now) { DefaultLocale = s.DefaultLocale, Ordinal = i })],
            ct).ConfigureAwait(false);
        await ctx.Session.Schema.UpsertLocalesAsync([.. code.Sites.SelectMany(s => s.Locales).Distinct(StringComparer.Ordinal)], ct).ConfigureAwait(false);
        await ctx.Session.Schema.SyncTreeTypesAsync([.. code.Types.Where(t => t.IsTreePage).Select(t => t.Key)], ct).ConfigureAwait(false);
    }
}

/// <summary>Loads the key history of the applied revisions (docs/spec/04-schema.md#reading-old-versions).</summary>
internal static class SchemaHistories
{
    /// <summary>
    /// The history, each applied hash's revision, and, where the history was completed just now, what it was: one recorded by a version of
    /// Aronia that didn't say what values under a key that changed hands read as (<see cref="SchemaHistory.IsComplete"/>), which the manifests tell.
    /// </summary>
    public static async ValueTask<(SchemaHistoryData Data, Dictionary<string, int> Revisions, CompletedHistory? Completed)> LoadAsync(ISchemaStore store, SchemaRevisionRow? latest, CancellationToken ct)
    {
        if (latest is null)
        {
            return (new SchemaHistoryData(), new Dictionary<string, int>(StringComparer.Ordinal), null);
        }
        if (latest.HistoryJson is { } json && SchemaHistory.Parse(json) is var complete && SchemaHistory.IsComplete(complete))
        {
            return (complete, Numbers(await store.GetRevisionsAsync(withManifests: false, ct).ConfigureAwait(false)), null);
        }
        // Revisions applied before the history, or all of it, was recorded: fold it from their manifests.
        var all = await store.GetRevisionsAsync(withManifests: true, ct).ConfigureAwait(false);
        return (Complete(all), Numbers(all), new CompletedHistory(all.ToDictionary(r => r.Number, r => r.AppliedAt), SchemaHistory.Parse(latest.HistoryJson)));
    }

    /// <summary>
    /// The history the manifests of all revisions tell, on from the last one recorded in full. What a version of Aronia recorded that didn't say it all
    /// contradicts them on a key that has gone round (it has a key as pruned that a field was renamed to since), so nothing of it is used,
    /// but for the fields pruned before the first manifest there is: no other tells of those.
    /// </summary>
    internal static SchemaHistoryData Complete(IReadOnlyList<SchemaRevisionRow> revisions)
    {
        var data = new SchemaHistoryData();
        ContentSchema? previous = null;
        foreach (var row in revisions)
        {
            ContentSchema schema;
            try
            {
                schema = ContentSchema.Parse(row.ManifestJson);
            }
            catch (InvalidManifestException)
            {
                continue;
            }
            var recorded = SchemaHistory.Parse(row.HistoryJson);
            if (previous is null)
            {
                data = new SchemaHistoryData
                {
                    Pruned = Gone(recorded.Pruned, schema.FindType),
                    ObjectPruned = Gone(recorded.ObjectPruned, name => schema.Objects.FirstOrDefault(o => o.Name == name)),
                };
            }
            data = SchemaHistory.IsComplete(recorded) ? recorded : SchemaHistory.Fold(data, previous, schema, row.Number, before345: true);
            schema.AttachHistory(new SchemaHistory(data, new Dictionary<string, int>()));
            previous = schema;
        }
        return data;

        // Of the sets the model has, without the keys one of its fields has (again).
        static Dictionary<string, Dictionary<string, int>>? Gone(Dictionary<string, Dictionary<string, int>>? pruned, Func<string, IFieldSet?> find) =>
            pruned?.Where(p => find(p.Key) is not null).ToDictionary(p => p.Key,
                p => p.Value.Where(k => find(p.Key)!.FindField(k.Key) is null).ToDictionary(StringComparer.Ordinal), StringComparer.Ordinal);
    }

    private static Dictionary<string, int> Numbers(IReadOnlyList<SchemaRevisionRow> rows)
    {
        var numbers = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            numbers.TryAdd(row.Hash, row.Number);
        }
        return numbers;
    }
}
