using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Aronia.Content;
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
[OperationReasons(NeedsConfirmationReason.DestructiveSteps, ConflictReason.RevisionMismatch, ConflictReason.ApprovalStale, ConflictReason.ConcurrentChange, RefusedReason.ApprovalRequired, UsageReason.NotSupported,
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
        return new SchemaResult(ctx.Schema.Hash, latest?.Hash == ctx.Schema.Hash, latest?.Hash, StoredJson.Parse(ctx.Schema.Json)!);
    }
}

internal sealed class PlanSchemaHandler : IOperationHandler<PlanSchema, SchemaPlanResult>
{
    public async ValueTask<SchemaPlanResult> Handle(PlanSchema op, OperationContext ctx, CancellationToken ct) => await CurrentAsync(ctx, ct).ConfigureAwait(false);

    /// <summary>The plan from the applied manifest to the code's, analysed, with its hash and whether a person approved it.</summary>
    public static async ValueTask<SchemaPlanResult> CurrentAsync(OperationContext ctx, CancellationToken ct) =>
        (await ReadAsync(ctx, ct).ConfigureAwait(false)).Result;

    /// <summary>
    /// <see cref="CurrentAsync"/> with what it was read from: the applied manifest and the code's, as applying the plan would read stored content.
    /// </summary>
    public static async ValueTask<(SchemaPlanResult Result, ContentSchema? Applied, ContentSchema Code)> ReadAsync(OperationContext ctx, CancellationToken ct)
    {
        var latest = await ctx.Session.Schema.GetLatestRevisionAsync(ct).ConfigureAwait(false);
        var applied = latest is null ? null : ContentSchema.Parse(latest.ManifestJson);
        // Planned without a history of its own, as applying plans it: the steps, and the hash a person approves, are the same.
        var code = ContentSchema.Parse(ctx.Schema.Json, ctx.Schema.PackageTypes, ctx.Schema.PackageObjectNames);
        var bare = code;
        if (applied is not null)
        {
            // What is stored may be under keys the applied manifest no longer names: only its history does. The code reads it as it
            // will once the plan is applied (this plan's renames included), so the analysis finds what applying it finds.
            var (history, revisions) = await SchemaHistories.LoadAsync(ctx.Session.Schema, latest, ct).ConfigureAwait(false);
            applied.AttachHistory(new SchemaHistory(history, revisions));
            code = code.With(new SchemaHistory(SchemaHistory.Fold(history, applied, code, latest!.Number + 1), revisions));
        }
        var plan = SchemaPlanner.Plan(applied, bare);
        plan = await SchemaAnalysis.RepairIndexesAsync(ctx, plan, code, ct).ConfigureAwait(false);
        plan = await SchemaAnalysis.AnalyzeAsync(ctx, plan, applied, code, ct).ConfigureAwait(false);
        var hash = SchemaRules.PlanHash(plan);
        return (new SchemaPlanResult(plan, plan.IsEmpty)
        {
            PlanHash = hash,
            Approved = await ctx.Session.Schema.GetSchemaApprovalAsync(hash, ct).ConfigureAwait(false) is not null,
            ApprovalPath = SchemaRules.ApprovalPath(hash),
        }, applied, code);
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
        var code = ContentSchema.Parse(ctx.Schema.Json, ctx.Schema.PackageTypes, ctx.Schema.PackageObjectNames);
        ctx.Schema = code;
        if (op.ExpectedHash is { } expected && expected != code.Hash)
        {
            throw Fail.Conflict(ConflictReason.RevisionMismatch,
                $"The plan was reviewed for manifest {expected}, but the code's manifest is {code.Hash}.",
                "Review the plan again (schema.plan), then apply it with the new hash.");
        }

        // Every start applies the schema, and nearly always there is nothing to do: that is seen without the lock (on SQLite, the right to
        // write), which this start would else wait for. Whatever is missing is looked at again under it.
        if (await UpToDateAsync(ctx, code, ct).ConfigureAwait(false) is { } current)
        {
            return current;
        }

        ITimer? stillWaiting = null;
        try
        {
            // The wait has no limit, and a starting host does nothing else meanwhile, so a long one is a warning. A short one is
            // ordinary: every start takes this lock for a moment.
            await ctx.Session.Schema.AcquireSchemaLockAsync(() =>
            {
                if (logger is not null)
                {
                    LogWaiting(logger);
                    stillWaiting = TimeProvider.System.CreateTimer(_ => LogStillWaiting(logger), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30));
                }
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            stillWaiting?.Dispose();
        }
        var latest = await ctx.Session.Schema.GetLatestRevisionAsync(ct).ConfigureAwait(false);
        var sameAsCode = latest is not null && latest.Hash == code.Hash;
        var applied = latest is null ? null : sameAsCode ? code : ContentSchema.Parse(latest.ManifestJson);
        // Reads go through the key history of the applied revisions, whatever happens next (a pending plan included), and so does the plan.
        var (history, revisions) = await SchemaHistories.LoadAsync(ctx.Session.Schema, latest, ct).ConfigureAwait(false);
        var appliedHistory = new SchemaHistory(history, revisions);
        if (!sameAsCode)
        {
            applied?.AttachHistory(appliedHistory);
        }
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
            if (!repair.IsEmpty)
            {
                await ctx.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
                repair = await SchemaAnalysis.AnalyzeAsync(ctx, repair, applied, code, ct).ConfigureAwait(false);
                CheckSupported(repair);
            }
            await SchemaApplication.ApplyAsync(ctx, repair, ct).ConfigureAwait(false);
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
        return await ApplyPlanAsync(ctx, op, code, applied, plan, new SchemaHistory(folded, nextRevisions), number, ct).ConfigureAwait(false);
    }

    /// <summary>The answer when the code's manifest is the applied one, with its indexes, sites, locales and tree types in place; null when there is something to do.</summary>
    private static async ValueTask<SchemaApplyResult?> UpToDateAsync(OperationContext ctx, ContentSchema code, CancellationToken ct)
    {
        var latest = await ctx.Session.Schema.GetLatestRevisionAsync(ct).ConfigureAwait(false);
        if (latest?.Hash != code.Hash || !SitesMatch(await ctx.Session.Schema.GetStoredSitesAsync(ct).ConfigureAwait(false), code))
        {
            return null;
        }
        var nothing = SchemaPlanner.Plan(code, code) with { Steps = [] };
        if (!(await SchemaAnalysis.RepairIndexesAsync(ctx, nothing, code, ct).ConfigureAwait(false)).IsEmpty)
        {
            return null;
        }
        var (history, revisions) = await SchemaHistories.LoadAsync(ctx.Session.Schema, latest, ct).ConfigureAwait(false);
        code.AttachHistory(new SchemaHistory(history, revisions));
        ctx.OnCommitted(() => ctx.Registry.Set(new SchemaView(code) { IsApplied = true, Latest = code.Hash }));
        return new SchemaApplyResult(false, latest.Number, code.Hash, nothing, ctx.DryRun);
    }

    /// <summary>Whether <see cref="SyncSitesAsync"/> would change nothing.</summary>
    private static bool SitesMatch(StoredSites stored, ContentSchema code)
    {
        var sites = stored.Sites.Where(s => s.Ordinal is not null).ToList();
        var trees = TreeTypesOf(code);
        return sites.Count == code.Sites.Count
            && SiteRows(code, default).All(row => sites.Exists(s => (s with { UpdatedAt = default }) == row))
            && LocalesOf(code).All(stored.Locales.Contains)
            && stored.TreeTypes.Count == trees.Count && trees.All(stored.TreeTypes.Contains);
    }

    private static IReadOnlyList<SiteRow> SiteRows(ContentSchema code, DateTimeOffset now) =>
        [.. code.Sites.Select((s, i) => new SiteRow(s.Id, string.Join(",", s.Locales) + "|" + s.UrlStrategy, now) { DefaultLocale = s.DefaultLocale, Ordinal = i })];

    private static IReadOnlyList<string> LocalesOf(ContentSchema code) => [.. code.Sites.SelectMany(s => s.Locales).Distinct(StringComparer.Ordinal)];

    private static IReadOnlyList<string> TreeTypesOf(ContentSchema code) => [.. code.Types.Where(t => t.IsTreePage).Select(t => t.Key)];

    private static void CheckSupported(SchemaPlan plan)
    {
        var blocked = plan.Steps.Where(s => !s.Supported).ToList();
        if (blocked.Count > 0)
        {
            // What the model's code threw may quote values: an error marked as a computed field's says so to whoever withholds them.
            var thrown = blocked.Where(s => s.Thrown is not null).ToList();
            var ownHints = blocked.Select(s => s.UnsupportedHint).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
            const string ExpandContract = "Revert those model changes, or follow expand/contract: add the new field or type, migrate the content with a content migration, then retire the old one.";
            throw Fail.Usage(UsageReason.NotSupported,
                "The schema plan has steps that can't be applied: " + string.Join("; ", blocked.Select(s => s.Description)) + "." +
                    string.Concat(thrown.Select(s => $" {s.Thrown}")),
                thrown.Count == blocked.Count
                    ? "Nothing was changed. The plan applies once the getters can compute every published entry."
                    : ownHints.Count == 0
                        ? ExpandContract
                        : string.Join(" ", ownHints) + (blocked.Any(s => s.UnsupportedHint is null) ? " " + ExpandContract : ""),
                [.. blocked.Select(s => new ProblemError($"/plan/steps/{SchemaRules.IndexOf(plan.Steps, s)}", "notSupported", s.Description)),
                    .. thrown.SelectMany(s => s.Affected.Select(entry =>
                        new ProblemError($"/plan/steps/{SchemaRules.IndexOf(plan.Steps, s)}", "fieldInvalid", ComputedValues.NotComputed) { Entry = entry }))]);
        }
    }

    private async ValueTask<SchemaApplyResult> ApplyPlanAsync(OperationContext ctx, ApplySchema op, ContentSchema code, ContentSchema? applied,
        SchemaPlan plan, SchemaHistory history, int number, CancellationToken ct)
    {
        // The analysis reads stored content, and the actions write it: both hold the publish lock, so no publish can
        // make a check stale between them (a type being retired gaining a live entry, a duplicate appearing, a text too long for a new index).
        plan = await SchemaAnalysis.RepairIndexesAsync(ctx, plan, code, ct).ConfigureAwait(false);
        if (plan.Steps.Any(s => s.Check != SchemaCheck.None || s.Actions.Any(a => a.Kind is not SchemaActionKind.DropIndex)))
        {
            await ctx.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
        }
        // The plan's renames and prunes are read through while it is analysed and applied.
        code.AttachHistory(history);
        // Draft writes don't take the publish lock, so the entries are locked before the analysis too: a draft a host on the
        // older model writes while the plan waits for them is part of what it is judged by.
        var locked = await SchemaApplication.LockAsync(ctx, plan, ct).ConfigureAwait(false);
        var planned = plan;
        plan = await SchemaAnalysis.AnalyzeAsync(ctx, plan, applied, code, ct).ConfigureAwait(false);
        CheckSupported(plan);
        // A confirm token binds to the plan the dry run showed.
        ctx.Observe("schema.plan", JsonSerializer.Serialize(SchemaRules.Bound(plan), AroniaJson.Context.SchemaPlan));
        await SchemaRules.CheckDestructiveAsync(ctx, policy, plan, op.AllowDestructive, op.Plan, ct).ConfigureAwait(false);
        // The plan's own actions keep the keys of the fields it changed up to date, but only when the keys were already
        // current for the applied model. Otherwise (a database from before fields had keys, say) the marker stays as it
        // was, and the startup rebuild after this apply fills every field's key.
        var keysCurrent = applied is null
            || await ctx.Session.Content.GetSortKeysMarkerAsync(ct).ConfigureAwait(false) == DocumentSortKeys.MarkerFor(applied);
        // The analysis has refused what it can foresee; pages that are only routed again are known as they are written.
        var uncomputed = ctx.Uncomputed = new UncomputedEntries();
        IReadOnlyList<string> tags;
        try
        {
            tags = await SchemaApplication.ApplyAsync(ctx, plan, ct, applied, tokens,
                new SchemaApplication.Judgement(locked, SchemaAnalysis.RemovingNothing(planned, plan))).ConfigureAwait(false);
        }
        finally
        {
            ctx.Uncomputed = null;
        }
        CheckSupported(SchemaAnalysis.Refuse(plan, uncomputed, code, reroutes: true));
        if (keysCurrent)
        {
            await ctx.Session.Content.SetSortKeysMarkerAsync(DocumentSortKeys.MarkerFor(code), ct).ConfigureAwait(false);
        }

        await ctx.Session.Schema.InsertRevisionAsync(new SchemaRevisionRow(
            ctx.NewId(), number, code.Hash, code.Json,
            JsonSerializer.Serialize(plan, AroniaJson.Context.SchemaPlan),
            ctx.Now, ctx.Actor.ToRef()) { HistoryJson = history.Serialize() }, ct).ConfigureAwait(false);
        await SyncSitesAsync(ctx, code, ct).ConfigureAwait(false);

        ctx.Emit(EventTypes.SchemaApplied, null, new SchemaAppliedPayload(number, plan.FromHash, plan.ToHash, plan.Steps), AroniaJson.Context.SchemaAppliedPayload, tags);
        ctx.OnCommitted(() => ctx.Registry.Set(new SchemaView(code) { IsApplied = true, Latest = code.Hash }));
        return new SchemaApplyResult(true, number, code.Hash, plan, ctx.DryRun);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Waiting for the schema lock, which another host's start or a schema.apply holds (on SQLite, whatever is writing)")]
    private static partial void LogWaiting(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Still waiting for the schema lock, which another host's start or a schema.apply holds (on SQLite, whatever is writing)")]
    private static partial void LogStillWaiting(ILogger logger);

    private static async ValueTask SyncSitesAsync(OperationContext ctx, ContentSchema code, CancellationToken ct)
    {
        await ctx.Session.Schema.UpsertSitesAsync(SiteRows(code, ctx.Now), ct).ConfigureAwait(false);
        await ctx.Session.Schema.UpsertLocalesAsync(LocalesOf(code), ct).ConfigureAwait(false);
        await ctx.Session.Schema.SyncTreeTypesAsync(TreeTypesOf(code), ct).ConfigureAwait(false);
    }
}

/// <summary>Loads the key history of the applied revisions (docs/spec/04-schema.md#reading-old-versions).</summary>
internal static class SchemaHistories
{
    /// <summary>The history the latest revision recorded, and each applied hash's revision.</summary>
    public static async ValueTask<(SchemaHistoryData Data, Dictionary<string, int> Revisions)> LoadAsync(ISchemaStore store, SchemaRevisionRow? latest, CancellationToken ct)
    {
        var numbers = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (hash, number) in latest is null ? [] : await store.GetRevisionsAsync(ct).ConfigureAwait(false))
        {
            numbers.TryAdd(hash, number);
        }
        return (SchemaHistory.Parse(latest?.HistoryJson), numbers);
    }
}
