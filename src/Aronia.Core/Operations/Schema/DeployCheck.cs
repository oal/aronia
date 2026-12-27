using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Content;
using Aronia.Hosting;
using Aronia.Json;
using Aronia.Operations.Access;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Serialization;
using Aronia.Storage;

namespace Aronia.Operations.Schema;

/// <summary>What a <see cref="DeployCheck"/> found, from the least serious to the most: of several, the report's outcome is the last in this list.</summary>
public enum DeployCheckOutcome
{
    /// <summary>The deploy would go through.</summary>
    Ok,

    /// <summary>The plan has destructive steps that a person has to approve first.</summary>
    NeedsApproval,

    /// <summary>Something couldn't be checked: the database was locked, out of reach or unreadable.</summary>
    Unchecked,

    /// <summary>A computed getter throws for published entries.</summary>
    GetterThrew,

    /// <summary>Startup, or applying the plan, would be refused.</summary>
    Refused,
}

/// <summary>The published entries of a type for which the getter of a computed field threw.</summary>
public sealed record DeployCheckFinding(string Type, string Field, long Entries, IReadOnlyList<Guid> Ids, string Exception, string Message);

/// <summary>What <c>schema check</c> found (docs/spec/04-schema.md#checking-before-a-deploy).</summary>
public sealed record DeployCheckReport
{
    public required DeployCheckOutcome Outcome { get; init; }

    public string? CodeHash { get; init; }

    public string? AppliedHash { get; init; }

    /// <summary>The database's system schema; null when there is no database, or it wasn't read.</summary>
    public SystemSchemaState? Database { get; init; }

    public SchemaPlan? Plan { get; init; }

    public string? PlanHash { get; init; }

    /// <summary>Whether the plan's destructive steps still need a person's approval here.</summary>
    public bool ApprovalNeeded { get; init; }

    public string? ApprovalPath { get; init; }

    /// <summary>How many published entries had their computed values computed.</summary>
    public long Computed { get; init; }

    public IReadOnlyList<DeployCheckFinding> Findings { get; init; } = [];

    /// <summary>Why startup, or applying the plan, would be refused.</summary>
    public IReadOnlyList<string> Refusals { get; init; } = [];

    /// <summary>What couldn't be checked, each with what to do about it.</summary>
    public IReadOnlyList<string> Unchecked { get; init; } = [];

    /// <summary>The reason of <see cref="Unchecked"/> when nothing could be checked: <c>databaseLocked</c>, <c>databaseUnreachable</c> or <c>checkIncomplete</c>.</summary>
    public string? UncheckedReason { get; init; }

    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>The report as <c>schema check --json</c> prints it.</summary>
    public JsonObject ToJson()
    {
        var findings = new JsonArray();
        foreach (var finding in Findings)
        {
            var ids = new JsonArray();
            foreach (var id in finding.Ids)
            {
                ids.Add((JsonNode)JsonValue.Create(id.ToString())!);
            }
            findings.Add((JsonNode)new JsonObject
            {
                ["type"] = finding.Type,
                ["field"] = finding.Field,
                ["entries"] = finding.Entries,
                ["ids"] = ids,
                ["exception"] = new JsonObject { ["type"] = finding.Exception, ["message"] = finding.Message },
            });
        }
        return new JsonObject
        {
            ["outcome"] = JsonNamingPolicy.CamelCase.ConvertName(Outcome.ToString()),
            ["database"] = Database is { } state ? JsonNamingPolicy.CamelCase.ConvertName(state.ToString()) : null,
            ["appliedHash"] = AppliedHash,
            ["codeHash"] = CodeHash,
            ["plan"] = Plan is null ? null : JsonSerializer.SerializeToNode(Plan, AroniaJson.Context.SchemaPlan),
            ["planHash"] = PlanHash,
            ["approvalNeeded"] = ApprovalNeeded,
            ["approvalPath"] = ApprovalPath,
            ["computed"] = new JsonObject { ["entries"] = Computed, ["failures"] = findings },
            ["refusals"] = Texts(Refusals),
            ["unchecked"] = Texts(Unchecked),
        };

        static JsonArray Texts(IReadOnlyList<string> texts)
        {
            var array = new JsonArray();
            foreach (var text in texts)
            {
                array.Add((JsonNode)JsonValue.Create(text)!);
            }
            return array;
        }
    }
}

/// <summary>
/// Whether the host's content model can be deployed to its database: what startup would do with the schema plan, and whether every
/// published entry's computed values can be computed (docs/spec/04-schema.md#checking-before-a-deploy). It only reads: it uses
/// <see cref="IStorage.InspectAsync"/> and read sessions, never an operation's, and takes no lock. So it runs before startup, instead of it.
/// </summary>
public sealed class DeployCheck(IServiceProvider services)
{
    private const int Page = 500;

    /// <summary>How many of a finding's entries are named.</summary>
    private const int Named = 5;

    private const string Restore = "Run it again once the database answers.";

    private readonly IStorage _storage = services.GetRequiredService<IStorage>();
    private readonly SchemaRegistry _registry = services.GetRequiredService<SchemaRegistry>();

    /// <param name="progress">Told how far a long run has come, now and then.</param>
    public async Task<DeployCheckReport> RunAsync(Action<string>? progress, CancellationToken cancellationToken)
    {
        var found = new Found();
        try
        {
            await CheckAsync(found, progress, cancellationToken).ConfigureAwait(false);
            await _storage.ConfirmInspectionAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (StorageHeldException ex)
        {
            found.Unchecked.Add(ex.Message);
            found.UncheckedReason = "databaseLocked";
        }
        catch (StorageUncheckedException ex)
        {
            found.Unchecked.Add(ex.Message);
            found.UncheckedReason = ex.Reason;
        }
        catch (AroniaStartupException ex)
        {
            found.Refusals.Add(ex.Message);
        }
        catch (Exception ex) when (_storage.IsSignInRefused(ex))
        {
            found.Unchecked.Add("The database refused the sign-in. Check its user and password in the connection string.");
            found.UncheckedReason = "databaseUnreachable";
        }
        catch (Exception ex) when (_storage.IsUnavailable(ex))
        {
            found.Unchecked.Add($"The database can't be reached: {ex.Message.TrimEnd('.')}. {Restore}");
            found.UncheckedReason = "databaseUnreachable";
        }
        catch (Exception ex) when (ex is System.Data.Common.DbException || ex.InnerException is System.Data.Common.DbException)
        {
            found.Unchecked.Add(found.Database == SystemSchemaState.Older
                ? $"The database's system schema is older than this build's and couldn't be read: {ex.Message.TrimEnd('.')}. Starting this build upgrades it."
                : $"The database couldn't be read: {ex.Message.TrimEnd('.')}. Check the connection and the database's name, and on Postgres that its user has SELECT on every table of Aronia's schema.");
            found.UncheckedReason = "checkIncomplete";
        }
        return found.Report(_registry.Schema.Hash);
    }

    private async Task CheckAsync(Found found, Action<string>? progress, CancellationToken ct)
    {
        try
        {
            StartingContentCheck.Check(ContentSchema.From(_registry.Model), services.GetService<RichTextOptions>());
        }
        catch (InvalidManifestException ex)
        {
            found.Refusals.Add(ex.Message);
        }
        if (services.GetService<Aronia.Media.IBlobStore>() is Aronia.Media.FileSystemBlobStore { MissingFolderProblem: { } folderProblem })
        {
            found.Warnings.Add(folderProblem);
        }
        var siteOnly = services.GetService<HostInfo>()?.SiteOnly == true;
        var inspection = await _storage.InspectAsync(ct).ConfigureAwait(false);
        found.Database = inspection.Database;
        found.Warnings.AddRange(inspection.Warnings);
        if (inspection.Database is null or SystemSchemaState.Empty)
        {
            found.Warnings.Add((inspection.Database is null ? "There is no database yet" : "Aronia has made nothing in the database yet") +
                (siteOnly
                    ? ". This site-only host doesn't make or migrate it: the host with the web,worker roles does, and this one waits for that and answers 503 until then, so there is no content to check. If this database has content, the connection points elsewhere."
                    : ": startup makes it, so there is no content to check. If this database has content, the connection points elsewhere."));
            return;
        }
        if (inspection.Database == SystemSchemaState.Older)
        {
            found.Warnings.Add(siteOnly
                ? "The database's system schema is older than this build's; the host with the web,worker roles upgrades it first, and this one waits until it has: the check read it as it is."
                : "The database's system schema is older than this build's, and startup upgrades it first: the check read it as it is.");
        }
        if (inspection.Database == SystemSchemaState.Newer)
        {
            found.Warnings.Add("The database's system schema is newer than this build's, and Aronia:Storage:AllowNewerDatabase lets the host start on it: the check read it as it is.");
        }

        ContentSchema code;
        SchemaPlan plan;
        await using (var read = await _storage.BeginReadAsync(ct).ConfigureAwait(false))
        {
            await NoteEnvironmentAsync(found, read, ct).ConfigureAwait(false);
            var latest = await read.Schema.GetLatestRevisionAsync(ct).ConfigureAwait(false);
            found.AppliedHash = latest?.Hash;
            if (latest is null)
            {
                found.Warnings.Add("The database has no content model applied, so there is no content to check.");
                return;
            }
            var context = Context(read, _registry.View.Schema);
            var hash = context.Schema.Hash;
            if (latest.Hash != hash && await read.Schema.HasRevisionAsync(hash, ct).ConfigureAwait(false))
            {
                // Startup applies nothing for a build the database has moved past: it follows the applied model, or refuses.
                var applied = ContentSchema.Parse(latest.ManifestJson);
                var (history, revisions) = await SchemaHistories.LoadAsync(read.Schema, latest, ct).ConfigureAwait(false);
                code = ContentSchema.Parse(context.Schema.Json, context.Schema.PackageTypes, context.Schema.PackageObjectNames);
                applied.AttachHistory(new SchemaHistory(history, revisions));
                code.AttachHistory(new SchemaHistory(history, revisions));
                var since = SchemaPlanner.Plan(code, applied);
                var incompatible = SchemaPlanner.Incompatible(since, applied, code);
                if (incompatible.Count > 0)
                {
                    found.Refusals.Add($"This build's content model ({hash}) is older than the one the database has applied ({latest.Hash}), and the changes " +
                        $"since aren't safe to run beside: {string.Join("; ", incompatible)}.");
                    return;
                }
                found.Warnings.Add("The database has applied a newer content model than this build's; this build runs beside it.");
                code.Follow(applied, since);
                plan = since with { Steps = [] };
            }
            else
            {
                var (result, applied, planned) = await PlanSchemaHandler.ReadAsync(context, ct).ConfigureAwait(false);
                (plan, code) = (result.Plan, planned);
                found.Plan = plan;
                found.PlanHash = result.PlanHash;
                found.ApprovalPath = result.ApprovalPath;
                foreach (var step in plan.Steps.Where(s => !s.Supported))
                {
                    // A getter that threw refuses its step in the host's plan too; that is reported as a finding, and exits 5 unless another
                    // step or check refuses the plan (exit 3).
                    if (step.Thrown is not null)
                    {
                        found.GetterRefused = true;
                    }
                    else
                    {
                        found.Refusals.Add(step.Description);
                    }
                }
                if (plan.Steps.Any(s => s.Actions.Any(a => a.Kind is SchemaActionKind.RerouteType or SchemaActionKind.RerouteSite)))
                {
                    found.Warnings.Add("The plan computes page addresses again. Two pages that would get one address are only found when it is applied.");
                }
                if (applied is not null && plan.HasDestructive)
                {
                    await CheckApprovalAsync(found, context, plan, ct).ConfigureAwait(false);
                }
            }
        }
        await ComputeAsync(found, plan, code, progress, ct).ConfigureAwait(false);
    }

    private async ValueTask NoteEnvironmentAsync(Found found, IStorageSession read, CancellationToken ct)
    {
        if (services.GetService<HostInfo>() is { } host && await read.Platform.GetEnvironmentAsync(ct).ConfigureAwait(false) is { } stored &&
            (stored.Name != host.Name || stored.Kind != host.Environment))
        {
            found.Warnings.Add($"This database belongs to another environment ({stored.Name}, {stored.Kind}); this host is {host.Name} ({host.Environment}). " +
                "It would start in restored mode, with outbound work off until aronia env adopt (a production host keeps it on). The plan is the same.");
        }
    }

    /// <summary>What applying the destructive steps would ask: at startup nothing applies them, and outside development a person approves the plan first.</summary>
    private async ValueTask CheckApprovalAsync(Found found, OperationContext context, SchemaPlan plan, CancellationToken ct)
    {
        var policy = services.GetRequiredService<ISchemaPolicy>();
        var approval = SchemaRules.ApprovalPath(SchemaRules.PlanHash(plan));
        try
        {
            await SchemaRules.CheckDestructiveAsync(context, policy, plan, requested: true, approvedPlan: null, ct, lockAccess: false).ConfigureAwait(false);
            found.Warnings.Add("The plan has destructive steps. Startup doesn't apply them: the host starts with writes refused until " +
                (policy.IsDevelopment ? "aronia schema apply --allow-destructive." : $"aronia schema apply --allow-destructive --plan {SchemaRules.PlanHash(plan)}, which has its approval."));
        }
        catch (ProblemException ex) when (ex.Problem.Reason is "approvalRequired" or "approvalStale")
        {
            found.ApprovalNeeded = true;
            found.ApprovalPath = approval;
        }
    }

    private OperationContext Context(IStorageSession session, ContentSchema schema)
    {
        var context = new OperationContext(services.GetRequiredService<OperationCatalog>().Get(typeof(PlanSchema)), Actor.System, dryRun: true,
            services.GetRequiredService<TimeProvider>(), session, _registry, services.GetRequiredService<IChangesetPolicy>(), services)
        {
            Approvals = services.GetRequiredService<Changesets.IApprovalPolicy>(),
            Access = services.GetRequiredService<AccessOptions>(),
        };
        context.Schema = schema;
        return context;
    }

    /// <summary>Computes every published entry of every type with computed values, a page and a read session at a time.</summary>
    private async Task ComputeAsync(Found found, SchemaPlan plan, ContentSchema code, Action<string>? progress, CancellationToken ct)
    {
        var said = Stopwatch.GetTimestamp();
        foreach (var type in code.Types.Where(t => t.CanBeEntry && t.Computed.Count > 0).OrderBy(t => t.Key, StringComparer.Ordinal))
        {
            // A plan that adds variants to a type publishes them where the invariant part is, so those count as published.
            var scope = plan.Steps.Any(s => s.Actions.Any(a => a.Kind == SchemaActionKind.CreateVariants && a.Type == type.Key)) ? EntryScope.Active : EntryScope.Live;
            var stored = SchemaAnalysis.StoredKey(plan, type.Key);
            var failures = new SortedDictionary<string, (long Entries, List<Guid> Ids, Exception First)>(StringComparer.Ordinal);
            long seen = 0;
            try
            {
                for (Guid? after = null; ;)
                {
                    IReadOnlyList<Guid> ids;
                    IReadOnlyList<(Guid Entry, JsonObject Fields)> projected;
                    await using (var read = await _storage.BeginReadAsync(ct).ConfigureAwait(false))
                    {
                        var context = Context(read, code);
                        ids = await context.Content.GetEntryIdsAsync(stored, scope, after, Page, ct).ConfigureAwait(false);
                        projected = await SchemaAnalysis.ProjectedFieldsAsync(context, plan, code, type, ids, ct).ConfigureAwait(false);
                    }
                    // Getters run outside the read transaction, so a slow one holds no lock, and between entries a stop is noticed.
                    foreach (var entry in projected.GroupBy(p => p.Entry))
                    {
                        ct.ThrowIfCancellationRequested();
                        // An entry counts once, however many of its locales a getter throws for.
                        var thrown = new Dictionary<string, Exception>(StringComparer.Ordinal);
                        foreach (var (_, fields) in entry)
                        {
                            ComputedValues.TryProject(_registry, type, fields, out var failure);
                            foreach (var field in failure?.Fields ?? [])
                            {
                                thrown.TryAdd(field, failure!.Exception);
                            }
                        }
                        foreach (var (field, exception) in thrown)
                        {
                            var known = failures.TryGetValue(field, out var f) ? f : (0, new List<Guid>(), exception);
                            if (known.Ids.Count < Named)
                            {
                                known.Ids.Add(entry.Key);
                            }
                            failures[field] = (known.Entries + 1, known.Ids, known.First);
                        }
                        seen++;
                    }
                    if (Stopwatch.GetElapsedTime(said) >= TimeSpan.FromSeconds(5))
                    {
                        progress?.Invoke($"Computed the values of {seen} published entries of '{type.Key}' so far.");
                        said = Stopwatch.GetTimestamp();
                    }
                    if (ids.Count < Page)
                    {
                        break;
                    }
                    after = ids[^1];
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !_storage.IsUnavailable(ex) && ex is not System.Data.Common.DbException)
            {
                // A plan that can't be applied may leave a type's stored values unreadable as the new model has them.
                found.Unchecked.Add($"The computed values of '{type.Key}' couldn't be checked: its stored entries can't be read as this model has them ({ex.GetType().Name}).");
                found.UncheckedReason = "checkIncomplete";
            }
            found.Computed += seen;
            found.Findings.AddRange(failures.Select(f => new DeployCheckFinding(type.Key, f.Key, f.Value.Entries, f.Value.Ids,
                f.Value.First.GetType().Name, UncomputedEntries.Cut(f.Value.First.Message))));
        }
    }

    private sealed class Found
    {
        public SystemSchemaState? Database;
        public string? AppliedHash, PlanHash, ApprovalPath, UncheckedReason;
        public SchemaPlan? Plan;
        public bool ApprovalNeeded, GetterRefused;
        public long Computed;
        public List<DeployCheckFinding> Findings { get; } = [];
        public List<string> Refusals { get; } = [];
        public List<string> Unchecked { get; } = [];
        public List<string> Warnings { get; } = [];

        public DeployCheckReport Report(string codeHash) => new()
        {
            Outcome = Refusals.Count > 0 ? DeployCheckOutcome.Refused
                : Findings.Count > 0 || GetterRefused ? DeployCheckOutcome.GetterThrew
                : Unchecked.Count > 0 ? DeployCheckOutcome.Unchecked
                : ApprovalNeeded ? DeployCheckOutcome.NeedsApproval
                : DeployCheckOutcome.Ok,
            Database = Database,
            AppliedHash = AppliedHash,
            CodeHash = codeHash,
            Plan = Plan,
            PlanHash = PlanHash,
            ApprovalNeeded = ApprovalNeeded,
            ApprovalPath = ApprovalPath,
            Computed = Computed,
            Findings = Findings,
            Refusals = Refusals,
            Unchecked = Unchecked,
            UncheckedReason = UncheckedReason,
            Warnings = Warnings,
        };
    }
}
