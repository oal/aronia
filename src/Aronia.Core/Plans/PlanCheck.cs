using System.Text.Json;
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

/// <summary>
/// Checks a plan without applying it (docs/spec/08-agents.md#plans; issue 507): what can be told from the plan, the
/// model and (in bulk) the entries it names, with every problem at once, without a transaction or low dry-run limit.
/// It reads nothing else and writes nothing; it takes no locks and emits no events. The result lists what it did not
/// check (routes, uniqueness, plan-wide permissions, stored fields the plan leaves alone, blobs, changesets).
/// </summary>
[Operation("plans.check", Effect = Effect.Read, Scope = Scopes.ContentRead, MaxInputBytes = InputSizes.Bulk, MaxInputBytesSetting = "Aronia:Plans:MaxRequestBytes",
    Summary = "Check a plan without applying it: types, fields and properties the model doesn't have; value shapes, patterns, limits and required fields (told apart from errors applying refuses); components, rich text and Markdown; keys and placement; and references, all at once, with a step and field path. Writes nothing, takes no locks, and has no transaction or low dry-run limit (up to Aronia:Plans:CheckStepLimit, default 50,000 steps). Says what it did not check: routes, uniqueness, permissions, stored fields left alone, blobs and changesets.")]
[HttpEndpoint("POST", "plans/check")]
[OperationReasons(UsageReason.TooComplex)]
[OperationExample("Check a plan before applying it", """{ "plan": { "version": 1, "namespace": "6f1c2a8e-0b7d-4e7a-9a3e-2c1f0d9b8a7c", "changeset": { "title": "Seed" }, "steps": [ { "create": "author", "key": "kari", "fields": { "name": "Kari Nordmann" } } ], "publish": false } }""")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CheckPlan : IOperation<PlanCheckResult>
{
    public required PlanDocument Plan { get; init; }
}

/// <summary>
/// What <c>plans.check</c> found. <see cref="Problems"/> stops at 100 while <see cref="ProblemCount"/> is the full
/// count. <see cref="PublishOnly"/> tells a problem only publishing would refuse from one applying refuses now; with
/// <c>publish: false</c> those are <see cref="Warnings"/> and do not make the plan invalid.
/// <see cref="NotChecked"/> says plainly what the check does not cover. <see cref="UnresolvedKeys"/> are keys no step
/// defines: applying looks them up in stored entries, which the check does not decide.
/// </summary>
public sealed record PlanCheckResult(bool Valid, IReadOnlyList<PlanCheckProblem> Problems, int ProblemCount)
{
    /// <summary>What the check does not cover, in plain words.</summary>
    public IReadOnlyList<string> NotChecked { get; init; } = [];

    /// <summary>Publishing-only problems a non-publishing plan may carry (at most 100; <see cref="WarningCount"/> is all).</summary>
    public IReadOnlyList<PlanCheckProblem> Warnings { get; init; } = [];

    /// <summary>How many publishing-only problems a non-publishing plan carries.</summary>
    public int WarningCount { get; init; }

    /// <summary>Work counted for the cost tests (steps and fields visited, link keys collected, characters described).</summary>
    [JsonIgnore]
    internal long Work { get; init; }

    /// <summary>Keys the plan uses that no create step defines (at most 100; <see cref="UnresolvedKeyCount"/> is all).</summary>
    public IReadOnlyList<PlanCheckUnresolvedKey> UnresolvedKeys { get; init; } = [];

    /// <summary>How many keys the plan uses that no create step defines.</summary>
    public int UnresolvedKeyCount { get; init; }
}

/// <summary>One problem a plan check found, with its step and field path.</summary>
/// <param name="Step">The step's index, or null for a problem with the plan itself.</param>
/// <param name="Path">A JSON Pointer into the plan (<c>/steps/3/fields/heading</c>).</param>
/// <param name="Code">The problem code applying or publishing would answer with (<c>usage</c>, <c>validation</c>, ...).</param>
/// <param name="Reason">The problem reason (<c>badInput</c>, <c>fieldInvalid</c>, <c>requiredMissing</c>, ...).</param>
/// <param name="Message">What is wrong, in a sentence.</param>
/// <param name="PublishOnly">True when applying writes the value and only publishing (or validating the changeset) refuses it.</param>
public sealed record PlanCheckProblem(int? Step, string Path, string Code, string Reason, string Message, bool PublishOnly);

/// <summary>A key a plan uses that no create step defines, so applying resolves it against stored entries.</summary>
public sealed record PlanCheckUnresolvedKey(int? Step, string Path, string Key, Guid? Id);

/// <summary>What a plan check does not check, the same for every plan.</summary>
public static class PlanCheck
{
    /// <summary>The most problems a result lists; <see cref="PlanCheckResult.ProblemCount"/> has the rest.</summary>
    public const int MaxListedProblems = 100;

    /// <summary>The checks a plan check does not do, in plain words.</summary>
    public static readonly IReadOnlyList<string> NotChecked =
    [
        "routes and tree placement: whether pages fit the tree and how deep it may be, a parent is a page in the same site that takes this child type, a neighbour is a sibling under the parent, pages take a free address and follow the route rules (applying and publishing check these)",
        "uniqueness: [Unique] fields and singleton keys against stored entries (publishing checks these)",
        "permissions on entries: the actor's rights to change the entries the plan names, and field permissions (the executor checks these when applying)",
        "plan-wide permissions: whether the actor may apply the plan (content.write) and, when it asks for them, publish it (content.publish), set visibility (content.visibility) or backdate entries (content.backdate)",
        "stored fields the plan leaves alone: required fields and limits of stored values a step doesn't give",
        "published content: whether a change keeps live content whole: required references stay live and visible, a published entry keeps its invariant locale, a live page keeps its children, and references and constraints of stored values the plan doesn't write (publishing checks these)",
        "references to stored entries outside the actor's grants: they answer as missing, so their existence isn't checked",
        "blobs: whether a $asset or blob value names a file already uploaded, and its media type (the host checks these when applying)",
        "whether a write changes anything: a set or create that writes the value already stored (or the defaults a changeset shows for an unpublished part) drafts nothing, so applying can accept a plan or a later delete/unpublish while the check refuses it",
        "publishedAt on an existing entry: whether it equals the time the entry first published (applying refuses a different time, and refuses a shared entry never published)",
        "changesets: whether changeset.id names an open changeset (applying checks this)",
        "runs: whether the actor already has as many unfinished runs as it may, for a plan large enough to apply as one (applying checks this)",
    ];
}

internal sealed class CheckPlanHandler(PlanOptions options) : IOperationHandler<CheckPlan, PlanCheckResult>
{
    public ValueTask<PlanCheckResult> Handle(CheckPlan op, OperationContext ctx, CancellationToken ct) =>
        PlanChecker.CheckAsync(ctx, op.Plan, options.CheckStepLimit, ct);
}

internal sealed class PlanChecker
{
    private readonly OperationContext _ctx;
    private readonly PlanDocument _plan;
    private readonly PlanNames _names;
    private readonly HashSet<string> _definedKeys = new(StringComparer.Ordinal);
    private readonly List<PlanCheckProblem> _problems = [];
    private readonly List<PlanCheckUnresolvedKey> _unresolved = [];
    private readonly HashSet<(int? Step, string Path, string Key)> _unresolvedSeen = [];
    private readonly List<PendingRef> _pending = [];
    private readonly HashSet<string> _extraNotChecked = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, PlanEntryState> _states = [];
    private readonly Dictionary<Guid, EntryInfo> _known = [];
    private readonly Dictionary<Guid, EntryHead> _storedHeads = [];
    private readonly Dictionary<Guid, EntryHead> _heads = [];
    private readonly Dictionary<Guid, EntryHead> _allHeads = [];
    private readonly Dictionary<Guid, ChangesetRow> _otherChangesets = [];
    private readonly HashSet<Guid> _leftBehind = [];
    private readonly HashSet<Guid> _otherChangeset = [];
    private readonly HashSet<Guid> _unknownAssetTypes = [];
    private readonly HashSet<string> _problemSeen = new(StringComparer.Ordinal);
    private readonly HashSet<Guid> _deleted = [];
    private readonly HashSet<Guid> _unpublishedAll = [];
    private readonly Dictionary<Guid, HashSet<string>> _unpublishedLocales = [];
    private readonly Dictionary<Guid, HashSet<string>> _drafts = [];
    private readonly HashSet<Guid> _layerCreated = [];
    private const long BaseNodeBudget = 1_000_000;

    /// <summary>The plan's own values multiply the fixed base: 20 times the plan's JSON nodes covers its snapshots and normalisation.</summary>
    private const int PlanNodeMultiplier = 20;

    private readonly long _nodeBudget;
    private long _chargedNodes;
    private long _work;
    private Guid? _layer;

    private PlanChecker(OperationContext ctx, PlanDocument plan, PlanNames names)
    {
        _ctx = ctx;
        _plan = plan;
        _names = names;
        _nodeBudget = BaseNodeBudget + PlanNodeMultiplier * PlanNodeCount(plan);
    }

    private sealed record EntryInfo(ContentTypeSchema Type, string? SiteId, int Step);

    private sealed record PendingRef(int Step, string? SiteId, string Path, PendingReference Reference);

    private sealed class PlanEntryState
    {
        public required ContentTypeSchema Type { get; init; }

        public bool Fresh { get; init; }

        public bool Partial { get; init; }

        public Dictionary<string, JsonObject> Snapshots { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, HashSet<string>> Touched { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, (int Step, PlanStep StepObj)> Last { get; } = new(StringComparer.Ordinal);
    }

    private sealed record StepInfo(
        ContentTypeSchema? Type,
        string? SiteId,
        Guid? Id,
        string? Key,
        string? Mode,
        ProblemException? TypeError,
        ProblemException? SiteError,
        ProblemException? KeyError,
        ProblemException? ModeError,
        bool SiteResolved,
        bool ExistingActive = false,
        bool CreatedInLayer = false,
        ProblemException? ExistingError = null);

    public static async ValueTask<PlanCheckResult> CheckAsync(OperationContext ctx, PlanDocument plan, int maxSteps, CancellationToken ct)
    {
        if (plan.Steps.Count > maxSteps)
        {
            throw Fail.Usage(UsageReason.TooComplex,
                $"The plan has {plan.Steps.Count} steps, more than the check limit ({maxSteps}).",
                $"Split the plan into at most {maxSteps} steps, or raise Aronia:Plans:CheckStepLimit on the host.");
        }
        var names = new PlanNames(plan, throwOnDuplicate: false);
        var checker = new PlanChecker(ctx, plan, names);
        return await checker.RunAsync(ct).ConfigureAwait(false);
    }

    private static ProblemException EntryExists(Guid id) =>
        Fail.Conflict(ConflictReason.EntryExists, $"The entry '{id}' already exists.", "Use mode upsert (the default) to update it.");

    private static ProblemException WrongTypeForExisting(Guid id, string storedType, string requested) =>
        Fail.Conflict(ConflictReason.EntryExists, $"The entry '{id}' is a '{storedType}', not a '{requested}'.", "Give the step another key.");

    private async ValueTask<PlanCheckResult> RunAsync(CancellationToken ct)
    {
        _layer = _plan.Changeset?.Id;
        if (_plan.Version != 1)
        {
            Add(null, "/version", "usage", "badInput", $"The plan has version {_plan.Version}; this version of Aronia applies version 1.");
        }
        // The properties of a step's targets are checked by the same rule plans.apply validates its input with.
        foreach (var error in new ApplyPlan { Plan = _plan }.Validate())
        {
            var pointer = error.Pointer.StartsWith("/plan/", StringComparison.Ordinal) ? error.Pointer["/plan".Length..] : error.Pointer;
            Add(StepOf(pointer), pointer, "usage", "badInput", error.Message);
        }
        if (_names.Problem is { } duplicate)
        {
            var step = _names.DuplicateStep;
            Add(step, step is { } s ? $"/steps/{s}/key" : "/key", "usage", "badInput", duplicate.Problem.Detail ?? duplicate.Problem.Title);
        }
        try
        {
            PlanExecutor.ValidatePublishedTimes(_plan, _names);
        }
        catch (ProblemException ex)
        {
            AddProblem(null, "/publishedAt", ex);
        }
        try
        {
            PlanExecutor.ValidateParentOrder(_ctx, _plan, _names);
        }
        catch (ProblemException ex) when (ex.Problem.Reason == "tooComplex")
        {
            var pointer = ex.Problem.Errors[0].Pointer;
            AddProblem(StepOf(pointer), pointer, ex);
        }
        catch (ProblemException)
        {
            // A step that names what it depends on wrongly: the passes below say so, with every other problem.
        }

        for (var i = 0; i < _plan.Steps.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            _work++;
            if (_plan.Steps[i].Key is { } key)
            {
                _definedKeys.Add(key);
            }
        }

        // First pass: the ids the plan names, read in bulk (never one by one), and the changesets of entries that exist
        // only in another changeset, also read in bulk.
        var infos = new StepInfo[_plan.Steps.Count];
        var ids = new HashSet<Guid>();
        for (var i = 0; i < _plan.Steps.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            _work++;
            var step = _plan.Steps[i];
            if (step.Create is not null)
            {
                if (step.Id is { } given)
                {
                    ids.Add(given);
                }
                else if (step.Key is { } key)
                {
                    try
                    {
                        ids.Add(_names.IdOf(key));
                    }
                    catch (ProblemException)
                    {
                        // Reported in the step's own turn, with its path.
                    }
                }
            }
            else if ((step.Set ?? step.Move ?? step.Delete ?? step.Unpublish) is { } target)
            {
                AddTargetId(ids, target);
            }
            AddTargetId(ids, step.Parent);
            AddTargetId(ids, step.After);
            AddTargetId(ids, step.Before);
        }

        if (ids.Count > 0)
        {
            foreach (var (id, head) in await _ctx.Content.GetEntryHeadsAsync(ids, ct).ConfigureAwait(false))
            {
                if (!_ctx.Actor.ReadsSite(head.SiteId))
                {
                    continue;
                }
                _storedHeads[id] = head;
                _allHeads[id] = head;
            }
        }
        var otherChangesets = _storedHeads.Values
            .Where(h => h.CreatedIn is { } createdIn && createdIn != _layer)
            .Select(h => h.CreatedIn!.Value)
            .Distinct()
            .ToList();
        if (otherChangesets.Count > 0)
        {
            foreach (var row in (await _ctx.Content.GetChangesetsAsync(otherChangesets, ct).ConfigureAwait(false)).Values)
            {
                _otherChangesets[row.Id] = row;
            }
        }
        foreach (var (id, head) in _storedHeads)
        {
            if (head.CreatedIn is { } createdIn && createdIn != _layer)
            {
                if (!_otherChangesets.TryGetValue(createdIn, out var other) || other.State is ChangesetStates.Abandoned or ChangesetStates.Published)
                {
                    // Left in an abandoned or published changeset: apply removes it and creates the entry afresh.
                    _leftBehind.Add(id);
                }
                else
                {
                    _otherChangeset.Add(id);
                }
            }
            else if (head.Lifecycle == "active")
            {
                _heads[id] = head;
            }
            if (head.CreatedIn == _layer && _layer is not null)
            {
                _layerCreated.Add(id);
            }
        }
        if (_layer is { } layer && _storedHeads.Count > 0)
        {
            // What the named changeset already holds for the plan's readable entries, in two bulk reads: its structural
            // changes and the entry/locale of its drafts (not their fields). An entry the actor may not read is never
            // used, so a hidden entry answers exactly as an id that doesn't exist does.
            foreach (var change in await _ctx.Content.GetChangesAsync(layer, ct).ConfigureAwait(false))
            {
                if (!_storedHeads.ContainsKey(change.EntryId))
                {
                    continue;
                }
                _work++;
                if (change.Kind == ChangeKinds.Delete)
                {
                    _deleted.Add(change.EntryId);
                    ForgetUnpublished(change.EntryId);
                }
                else if (change.Kind == ChangeKinds.Unpublish)
                {
                    MarkUnpublished(change.EntryId, change.Locale);
                }
            }
            var readableIds = _storedHeads.Keys.ToList();
            foreach (var (entryId, locale) in await _ctx.Content.GetChangesetDraftPartsAsync(layer, readableIds, ct).ConfigureAwait(false))
            {
                _work++;
                AddDraft(entryId, locale);
            }
        }

        var modes = new string?[_plan.Steps.Count];
        var modeErrors = new ProblemException?[_plan.Steps.Count];
        var stepIds = new Guid?[_plan.Steps.Count];
        var keyErrors = new ProblemException?[_plan.Steps.Count];
        for (var i = 0; i < _plan.Steps.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            _work++;
            var step = _plan.Steps[i];
            if (step.Create is null)
            {
                continue;
            }
            try
            {
                modes[i] = PlanExecutor.Mode(step);
            }
            catch (ProblemException ex)
            {
                modeErrors[i] = ex;
            }
            if (step.Id is { } given)
            {
                stepIds[i] = given;
            }
            else if (step.Key is { } key)
            {
                try
                {
                    stepIds[i] = _names.IdOf(key);
                }
                catch (ProblemException ex)
                {
                    keyErrors[i] = ex;
                }
            }
        }

        // CreateFirst makes every fresh create step before any step runs, so the non-update create steps are classified
        // first: an earlier mode-update step can then see what the plan itself creates.
        for (var updatePass = 0; updatePass < 2; updatePass++)
        {
            for (var i = 0; i < _plan.Steps.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                _work++;
                var step = _plan.Steps[i];
                if (step.Create is null || (modes[i] == "update") != (updatePass == 1))
                {
                    continue;
                }
                var mode = modes[i];
                var modeError = modeErrors[i];
                var id = stepIds[i];
                var keyError = keyErrors[i];
                ContentTypeSchema? type = null;
                string? siteId = null;
                var siteResolved = false;
                ProblemException? typeError = null;
                ProblemException? siteError = null;
                ProblemException? existingError = null;
                var existingActive = false;
                var createdInLayer = false;
                if (id is { } knownId)
                {
                    if (_known.TryGetValue(knownId, out var earlier))
                    {
                        existingActive = true;
                        createdInLayer = true;
                        var requested = _ctx.Schema.FindType(step.Create);
                        if (mode == "create")
                        {
                            existingError = EntryExists(knownId);
                        }
                        else if (requested?.Key != earlier.Type.Key)
                        {
                            existingError = WrongTypeForExisting(knownId, earlier.Type.Key, step.Create);
                        }
                        else
                        {
                            type = earlier.Type;
                            siteId = earlier.SiteId;
                            siteResolved = true;
                        }
                    }
                    else if (_otherChangeset.Contains(knownId))
                    {
                        existingError = Fail.Conflict(ConflictReason.EntryInAnotherChangeset,
                            $"The entry '{knownId}' exists only in another changeset, not in the one the plan applies into.",
                            "Publish or abandon that changeset, or apply the plan into it.",
                            extensions: new JsonObject { ["entry"] = knownId.ToString() });
                    }
                    else if (_heads.TryGetValue(knownId, out var activeHead))
                    {
                        existingActive = true;
                        createdInLayer = _layer is not null && activeHead.CreatedIn == _layer;
                        var existingType = _ctx.Schema.FindType(activeHead.Type) ?? _ctx.Schema.FindTypeOrAlias(activeHead.Type);
                        var requested = _ctx.Schema.FindType(step.Create);
                        if (mode == "create")
                        {
                            existingError = EntryExists(knownId);
                        }
                        else if (requested?.Key != existingType?.Key)
                        {
                            existingError = WrongTypeForExisting(knownId, activeHead.Type, step.Create);
                        }
                        else
                        {
                            type = existingType;
                            siteId = activeHead.SiteId;
                            siteResolved = true;
                        }
                    }
                    else if (_storedHeads.TryGetValue(knownId, out var storedHead) && !_leftBehind.Contains(knownId) && storedHead.Lifecycle != "active")
                    {
                        if (mode == "create")
                        {
                            existingError = EntryExists(knownId);
                        }
                        else
                        {
                            var requested = _ctx.Schema.FindType(step.Create);
                            var storedType = _ctx.Schema.FindType(storedHead.Type) ?? _ctx.Schema.FindTypeOrAlias(storedHead.Type);
                            if (requested?.Key != storedType?.Key)
                            {
                                existingError = WrongTypeForExisting(knownId, storedHead.Type, step.Create);
                            }
                            else if (WritesNothing(step))
                            {
                                // No fields and no visibility/placement/publishedAt: UpdateAsync returns unchanged before loading.
                                existingActive = true;
                                createdInLayer = _layer is not null && storedHead.CreatedIn == _layer;
                                type = storedType;
                                siteId = storedHead.SiteId;
                                siteResolved = true;
                            }
                            else
                            {
                                existingError = Fail.NotFound(NotFoundReason.Entry, $"There is no entry '{knownId}'.");
                            }
                        }
                    }
                }
                if (existingError is null && !existingActive)
                {
                    try
                    {
                        type = CreateEntryHandler.ResolveType(_ctx.Schema, step.Create);
                    }
                    catch (ProblemException ex)
                    {
                        typeError = ex;
                    }
                    if (type is not null)
                    {
                        try
                        {
                            siteId = CreateEntryHandler.CheckSite(_ctx, type, step.Site);
                            siteResolved = true;
                        }
                        catch (ProblemException ex)
                        {
                            siteError = ex;
                        }
                    }
                }
                infos[i] = new StepInfo(type, siteId, id, step.Key, mode, typeError, siteError, keyError, modeError, siteResolved, existingActive, createdInLayer, existingError);
                if (id is { } createId && type is not null && mode != "update" && existingError is null && !existingActive && !_known.ContainsKey(createId))
                {
                    // An entry this plan creates (or recreates after it was left behind) is real for references and later steps.
                    _known[createId] = new EntryInfo(type, siteId, i);
                }
            }
        }

        // Plan-created entries are real for a reference check at this point: their type and site are known.
        foreach (var (id, info) in _known)
        {
            _allHeads[id] = new EntryHead(id, info.Type.Key, info.SiteId, "active", CreatedIn: _layer);
        }

        for (var i = 0; i < _plan.Steps.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            _work++;
            await CheckStepAsync(i, _plan.Steps[i], infos[i], ct).ConfigureAwait(false);
        }

        // Final states: required fields and constraints, as publishing would refuse them (apply only warns on a draft
        // write, except where the normaliser itself refused the value above).
        CheckFinalStates();
        await CheckReferencesAsync(ct).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();
        var orderedProblems = _problems
            .OrderBy(p => p.Step ?? -1)
            .ThenBy(p => p.Path, StringComparer.Ordinal)
            .ThenBy(p => p.Reason, StringComparer.Ordinal)
            .ThenBy(p => p.Message, StringComparer.Ordinal)
            .ToList();
        _work += orderedProblems.Count;
        var problemPaths = new Dictionary<int, HashSet<string>>();
        var problemAncestors = new Dictionary<int, HashSet<string>>();
        foreach (var problem in orderedProblems)
        {
            _work++;
            var step = problem.Step ?? -1;
            var exact = problemPaths.TryGetValue(step, out var knownExact) ? knownExact : problemPaths[step] = new(StringComparer.Ordinal);
            exact.Add(problem.Path);
            var ancestors = problemAncestors.TryGetValue(step, out var knownAncestors) ? knownAncestors : problemAncestors[step] = new(StringComparer.Ordinal);
            AddPathAndAncestors(ancestors, problem.Path);
        }
        var unresolved = new List<PlanCheckUnresolvedKey>();
        foreach (var key in _unresolved)
        {
            ct.ThrowIfCancellationRequested();
            _work++;
            var step = key.Step ?? -1;
            var covered = problemAncestors.TryGetValue(step, out var ancestors) && ancestors.Contains(key.Path);
            if (!covered && problemPaths.TryGetValue(step, out var exact))
            {
                foreach (var ancestor in Ancestors(key.Path))
                {
                    _work++;
                    if (exact.Contains(ancestor))
                    {
                        covered = true;
                        break;
                    }
                }
            }
            if (!covered)
            {
                unresolved.Add(key);
            }
        }
        var orderedKeys = unresolved
            .OrderBy(k => k.Step ?? -1)
            .ThenBy(k => k.Path, StringComparer.Ordinal)
            .ThenBy(k => k.Key, StringComparer.Ordinal)
            .ToList();
        // With publish: false, publishing-only problems are warnings: the plan is valid and applying accepts it.
        var warnings = _plan.Publish ? [] : orderedProblems.Where(p => p.PublishOnly).ToList();
        var problems = _plan.Publish ? orderedProblems : orderedProblems.Where(p => !p.PublishOnly).ToList();
        var notChecked = new List<string>(PlanCheck.NotChecked);
        notChecked.AddRange(_extraNotChecked.Order(StringComparer.Ordinal));
        PlanCheckProblem Described(PlanCheckProblem problem) => problem with { Message = _names.DescribeIds(problem.Message) };
        return new PlanCheckResult(problems.Count == 0, [.. problems.Take(PlanCheck.MaxListedProblems).Select(Described)], problems.Count)
        {
            NotChecked = notChecked,
            Warnings = [.. warnings.Take(PlanCheck.MaxListedProblems).Select(Described)],
            WarningCount = warnings.Count,
            UnresolvedKeys = [.. orderedKeys.Take(PlanCheck.MaxListedProblems)],
            UnresolvedKeyCount = orderedKeys.Count,
            Work = _work + _names.DescribeWork,
        };
    }

    private static void AddPathAndAncestors(HashSet<string> paths, string path)
    {
        for (var at = path; ; )
        {
            paths.Add(at);
            var slash = at.LastIndexOf('/');
            if (slash <= 0)
            {
                break;
            }
            at = at[..slash];
        }
    }

    private static IEnumerable<string> Ancestors(string path)
    {
        for (var at = path; ; )
        {
            yield return at;
            var slash = at.LastIndexOf('/');
            if (slash <= 0)
            {
                yield break;
            }
            at = at[..slash];
        }
    }

    private void AddTargetId(HashSet<Guid> ids, JsonNode? target)
    {
        if (target is null || (target is JsonObject o && (o.ContainsKey("path") || (o["$key"] is null && o["id"] is null))))
        {
            return;
        }
        try
        {
            ids.Add(PlanExecutor.Target(target, key => _names.IdOf(key)));
        }
        catch (ProblemException)
        {
            // Reported in the step's own turn, with its path.
        }
    }

    private string LocaleKey(ContentTypeSchema type, string? requested, string? siteId, bool siteResolved)
    {
        if (!type.HasVariants)
        {
            return PartRow.Invariant;
        }
        if (requested is not null)
        {
            return requested;
        }
        return siteResolved || siteId is not null ? EntryLoader.DefaultLocale(_ctx.Schema, siteId) : EntryLoader.DefaultLocale(_ctx.Schema, null);
    }

    private async ValueTask CheckStepAsync(int index, PlanStep step, StepInfo info, CancellationToken ct)
    {
        var action = step.Action;
        if (action == "none")
        {
            Add(index, "/steps/" + index, "usage", "badInput", "A step names one of create, set, move, delete or unpublish.");
            return;
        }
        if (step.PublishedAt is not null && action != "create")
        {
            Add(index, "/publishedAt", "usage", "badInput", "publishedAt goes on a create step.");
        }
        if (step.Visibility is not null && action is not ("create" or "set"))
        {
            Add(index, "/visibility", "usage", "badInput", "visibility goes on a create or set step.");
        }
        if (step.Visibility is not null && action is "create" or "set")
        {
            try
            {
                _ = _ctx.Schema.ParseVisibility(step.Visibility, "/visibility");
            }
            catch (ProblemException ex)
            {
                AddProblem(index, "/visibility", ex);
            }
        }
        if (step.Mode is not null && action == "create")
        {
            try
            {
                _ = PlanExecutor.Mode(step);
            }
            catch (ProblemException ex)
            {
                AddProblem(index, "/mode", ex);
            }
        }

        switch (action)
        {
            case "create":
                await CheckCreateAsync(index, step, info, ct).ConfigureAwait(false);
                break;
            case "set":
                await CheckSetAsync(index, step, ct).ConfigureAwait(false);
                break;
            case "move":
                await CheckMoveAsync(index, step, ct).ConfigureAwait(false);
                break;
            case "delete":
                await CheckTargetStepAsync(index, step, "delete", step.Delete!, ct).ConfigureAwait(false);
                break;
            case "unpublish":
                await CheckTargetStepAsync(index, step, "unpublish", step.Unpublish!, ct).ConfigureAwait(false);
                break;
        }
    }

    private async ValueTask CheckCreateAsync(int index, PlanStep step, StepInfo info, CancellationToken ct)
    {
        if (info.ExistingError is { } existingError)
        {
            AddProblem(index, "/create", existingError);
            return;
        }
        if (info.TypeError is { } typeError)
        {
            AddProblem(index, "/create", typeError);
        }
        if (info.SiteError is { } siteError)
        {
            AddProblem(index, "/site", siteError);
        }
        if (info.KeyError is { } keyError)
        {
            AddProblem(index, "/key", keyError);
        }
        if (info.ModeError is { } modeError)
        {
            AddProblem(index, "/mode", modeError);
        }
        var type = info.Type;
        var id = info.Id;
        var hasFields = step.Fields is { Count: > 0 };
        if (id is { } plannedId && !info.ExistingActive && _known.TryGetValue(plannedId, out var planned) && type is not null && planned.Type.Key != type.Key)
        {
            // CreateFirst makes the plan's fresh creates before any step; an earlier-in-step-order mode-update step
            // then meets the entry the plan itself creates (possibly of another type).
            AddProblem(index, "/create", WrongTypeForExisting(plannedId, planned.Type.Key, step.Create!));
            return;
        }
        if (info.Mode == "update" && (id is null || (!info.ExistingActive && !(id is { } knownId && _known.ContainsKey(knownId)))))
        {
            Add(index, "/create", "not_found", "entry", id is { } missing ? $"There is no entry '{missing}' to update." : "A create with mode update needs a key or id to name the entry.");
            return;
        }
        if (type is null)
        {
            await CheckFieldsDirectivesAsync(index, step, null, null, ct).ConfigureAwait(false);
            return;
        }
        var localeValid = true;
        if (step.Locale is not null && !(info.ExistingActive && !hasFields))
        {
            try
            {
                _ = EntryLoader.CheckLocale(_ctx.Schema, info.SiteId, step.Locale);
            }
            catch (ProblemException ex)
            {
                localeValid = false;
                AddProblem(index, "/locale", ex);
            }
        }
        if (step.PublishedAt is { } publishedAt)
        {
            try
            {
                _ = OriginalPublishTimes.Check(_ctx, publishedAt, $"/steps/{index}/publishedAt");
            }
            catch (ProblemException ex)
            {
                AddProblem(null, $"/steps/{index}/publishedAt", ex);
            }
        }

        // When the entry already exists, apply updates it: the create-only type, site and placement rules don't run.
        if (!info.ExistingActive)
        {
            var parent = TargetRef(index, step.Parent, "/parent", out var parentPath);
            var after = TargetRef(index, step.After, "/after", out _);
            var before = TargetRef(index, step.Before, "/before", out _);
            try
            {
                CreateEntryHandler.ValidatePlacement(type, parent is not null || parentPath ? new EntryRef(parent?.Id ?? Guid.Empty) : null, after, before);
            }
            catch (ProblemException ex)
            {
                AddProblem(index, "/parent", ex);
            }
            CheckReferenceTarget(index, parent, "/parent");
            CheckReferenceTarget(index, after, "/after");
            CheckReferenceTarget(index, before, "/before");
        }
        else if (step.After is not null || step.Before is not null)
        {
            // An existing page still moves to the sibling a step names; its parent is not used.
            if (!type.IsTreePage)
            {
                Add(index, "/create", "usage", "badInput", $"'{type.Key}' entries aren't placed in a site's tree, so they can't be moved. Only tree pages (route pattern .Parent().Slug()) move; other pages follow their route pattern.");
            }
            var after = TargetRef(index, step.After, "/after", out _);
            var before = TargetRef(index, step.Before, "/before", out _);
            CheckReferenceTarget(index, after, "/after");
            CheckReferenceTarget(index, before, "/before");
        }

        if (!localeValid)
        {
            await CheckFieldsDirectivesAsync(index, step, type, info.SiteId, ct).ConfigureAwait(false);
            return;
        }
        var localeKey = LocaleKey(type, step.Locale, info.SiteId, info.SiteResolved);
        var touchedLocales = TouchedLocales(type, step, info.SiteId, info.SiteResolved);
        if (touchedLocales is { Count: > 0 } && id is { } takenId && IsTakenDown(takenId, touchedLocales))
        {
            Add(index, "/create", "usage", "badInput", TakenDownMessage(takenId));
            await CheckFieldsDirectivesAsync(index, step, type, info.SiteId, ct).ConfigureAwait(false);
            return;
        }
        PlanEntryState? state = null;
        if (id is { } stateId && info.ExistingError is null)
        {
            if (_states.TryGetValue(stateId, out var existingState))
            {
                if (existingState.Type.Key == type.Key)
                {
                    // A create without fields writes nothing and adds no locale's snapshot; a fresh entry's state was
                    // made when its create step first gave it fields (or was planned), not by later empty creates.
                    state = hasFields ? StateFor(stateId, type, info.SiteId, localeKey, index, step) : existingState;
                }
            }
            else if (hasFields || !info.ExistingActive)
            {
                state = StateFor(stateId, type, info.SiteId, localeKey, index, step);
            }
        }
        if (state is not null && state.Fresh && type.IsSingleton && type.SingletonKey is { } keyField)
        {
            CheckSingletonKey(index, type, keyField, step, state);
        }

        if (state is not null)
        {
            if (hasFields)
            {
                var changed = await ApplyFieldsToStateAsync(index, step, state, localeKey, type, info.SiteId, ct).ConfigureAwait(false);
                // A fresh entry's create step owns its final state's warnings, even when its fields changed nothing from
                // the defaults; an existing entry's warnings point to the last step that changed a value.
                if (changed || state.Fresh)
                {
                    state.Last[localeKey] = (index, step);
                }
            }
            else if (state.Fresh && state.Snapshots.ContainsKey(localeKey))
            {
                state.Last[localeKey] = (index, step);
            }
        }
        else if (id is null)
        {
            // A keyless create (or one whose id couldn't be resolved yet, or a duplicate id of another type): validate its fields as a state of its own.
            var current = type.CreateDefaults();
            var touched = new HashSet<string>(StringComparer.Ordinal);
            var (updated, _) = await ApplyFieldsAsync(index, step, type, info.SiteId, current, info.Mode == "update" || _heads.ContainsKey(id ?? Guid.Empty), touched, "/fields", ct).ConfigureAwait(false);
            CheckState(updated, type, touched, partial: info.Mode == "update" || (id is { } mismatchId && _heads.ContainsKey(mismatchId)), index, step);
        }
        if (touchedLocales is { Count: > 0 } && id is { } writtenId && info.ExistingActive && state?.Fresh != true)
        {
            foreach (var locale in touchedLocales)
            {
                AddDraft(writtenId, locale);
            }
        }
    }

    private HashSet<string>? TouchedLocales(ContentTypeSchema type, PlanStep step, string? siteId, bool siteResolved)
    {
        if (step.Fields is not { Count: > 0 })
        {
            return null;
        }
        var locales = new HashSet<string>(StringComparer.Ordinal);
        if (!type.HasVariants)
        {
            locales.Add(PartRow.Invariant);
            return locales;
        }
        var locale = LocaleKey(type, step.Locale, siteId, siteResolved);
        foreach (var key in step.Fields.Select(p => EntryWrites.TopField(p.Key)))
        {
            if (type.FindField(key) is { } field)
            {
                locales.Add(field.Localized ? locale : PartRow.Invariant);
            }
        }
        return locales;
    }

    private void AddDraft(Guid id, string locale)
    {
        if (!_drafts.TryGetValue(id, out var drafts))
        {
            _drafts[id] = drafts = new HashSet<string>(StringComparer.Ordinal);
        }
        drafts.Add(locale);
    }

    private void MarkUnpublished(Guid id, string? locale)
    {
        if (locale is null)
        {
            _unpublishedAll.Add(id);
            return;
        }
        if (!_unpublishedLocales.TryGetValue(id, out var locales))
        {
            _unpublishedLocales[id] = locales = new HashSet<string>(StringComparer.Ordinal);
        }
        locales.Add(locale);
    }

    private void ForgetUnpublished(Guid id)
    {
        _unpublishedAll.Remove(id);
        _unpublishedLocales.Remove(id);
    }

    private bool IsTakenDown(Guid id, IReadOnlySet<string> touchedLocales)
    {
        if (_deleted.Contains(id) || _unpublishedAll.Contains(id))
        {
            return true;
        }
        if (!_unpublishedLocales.TryGetValue(id, out var locales))
        {
            return false;
        }
        foreach (var part in touchedLocales)
        {
            _work++;
            if (locales.Contains(part))
            {
                return true;
            }
        }
        return false;
    }

    private static string TakenDownMessage(Guid id) => $"The changeset takes the entry '{id}' down, so it can't also draft it.";

    private static bool WritesNothing(PlanStep step) =>
        step.Fields is not { Count: > 0 } && step.Visibility is null && step.After is null && step.Before is null && step.PublishedAt is null;

    /// <summary>A field whose values carry no component keys and nest nothing: checking one doesn't need the entry's other fields.</summary>
    private static bool IsSimpleField(FieldKind kind) => kind is FieldKind.Text or FieldKind.Number or FieldKind.Boolean or FieldKind.Date
        or FieldKind.Time or FieldKind.Instant or FieldKind.Slug or FieldKind.Link or FieldKind.Ref or FieldKind.Refs or FieldKind.Asset
        or FieldKind.Decimal or FieldKind.Enum or FieldKind.Geo or FieldKind.Blob;

    private void CheckSingletonKey(int index, ContentTypeSchema type, string keyField, PlanStep step, PlanEntryState state)
    {
        if (state.Partial)
        {
            return;
        }
        var raw = step.Fields?[keyField] is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
        if (raw is null || raw.Trim().Length == 0)
        {
            var hint = type.FindField(keyField) is { Retired: true }
                ? $"'{keyField}' is retired, so no new {type.Key} can be created. Remove [Retired] in the model to create one."
                : $"Send fields.{keyField}.";
            Add(index, $"/fields/{Escape(keyField)}", "usage", "badInput", $"A {type.Key} is named by its '{keyField}' within its site; set it when creating it. {hint}");
            return;
        }
        if (type.FindField(keyField) is { } field)
        {
            var holder = new JsonObject { [keyField] = raw };
            foreach (var issue in FieldValues.CheckField(field, holder, "/fields", null, _ctx.Patterns))
            {
                Add(index, $"/steps/{index}/fields/{Escape(keyField)}", "validation", issue.Code, issue.Message);
            }
        }
    }

    private PlanEntryState StateFor(Guid id, ContentTypeSchema type, string? siteId, string localeKey, int index, PlanStep step)
    {
        if (!_states.TryGetValue(id, out var state))
        {
            var fresh = _known.ContainsKey(id);
            state = new PlanEntryState { Type = type, Fresh = fresh, Partial = !fresh };
            state.Snapshots[localeKey] = type.CreateDefaults();
            state.Touched[localeKey] = [];
            state.Last[localeKey] = (index, step);
            _states[id] = state;
        }
        else if (!state.Snapshots.ContainsKey(localeKey))
        {
            state.Snapshots[localeKey] = NewSnapshot(state, type);
            state.Touched[localeKey] = [];
            state.Last[localeKey] = (index, step);
        }
        return state;
    }

    private async ValueTask CheckSetAsync(int index, PlanStep step, CancellationToken ct)
    {
        var target = step.Set!;
        var key = KeyOf(target);
        if (key is not null)
        {
            NoteKey(index, "/set", key);
        }
        Guid? id = null;
        try
        {
            id = PlanExecutor.Target(target, k => _names.IdOf(k));
        }
        catch (ProblemException ex)
        {
            AddProblem(index, "/set", ex);
        }
        if (step.Fields is not { Count: > 0 })
        {
            // A set without fields changes nothing and doesn't load the entry.
            return;
        }
        var info = id is { } knownId ? KnownEntry(knownId) : null;
        if (info is null)
        {
            if (id is { } missing && !_heads.ContainsKey(missing))
            {
                Add(index, "/set", "not_found", "entry", $"There is no entry '{missing}'.");
            }
            // The type of an entry no create step defines is stored: validate the field directives only, never guess its type.
            _extraNotChecked.Add("fields of steps whose target entry isn't found or has no readable type");
            await CheckFieldsDirectivesAsync(index, step, null, null, ct).ConfigureAwait(false);
            return;
        }
        var type = info.Type;
        var siteId = info.SiteId;
        var localeValid = true;
        if (step.Locale is not null)
        {
            try
            {
                _ = EntryLoader.CheckLocale(_ctx.Schema, siteId, step.Locale);
            }
            catch (ProblemException ex)
            {
                localeValid = false;
                AddProblem(index, "/locale", ex);
            }
        }
        if (!localeValid)
        {
            await CheckFieldsDirectivesAsync(index, step, type, siteId, ct).ConfigureAwait(false);
            return;
        }
        var localeKey = LocaleKey(type, step.Locale, siteId, siteResolved: true);
        var touchedLocales = TouchedLocales(type, step, siteId, siteResolved: true);
        if (touchedLocales is { Count: > 0 } && id is { } taken && IsTakenDown(taken, touchedLocales))
        {
            Add(index, "/set", "usage", "badInput", TakenDownMessage(taken));
            await CheckFieldsDirectivesAsync(index, step, type, siteId, ct).ConfigureAwait(false);
            return;
        }
        PlanEntryState? stateRef = null;
        if (id is { } knownId2)
        {
            // Stored entries are tracked from their defaults in one partial state, so a later step on the same entry
            // sees what the earlier ones wrote and final field warnings are reported once, at the last step that wrote.
            var state = StateFor(knownId2, type, siteId, localeKey, index, step);
            stateRef = state;
            if (await ApplyFieldsToStateAsync(index, step, state, localeKey, type, siteId, ct).ConfigureAwait(false))
            {
                state.Last[localeKey] = (index, step);
            }
        }
        if (touchedLocales is { Count: > 0 } && id is { } writtenId && stateRef?.Fresh != true)
        {
            foreach (var locale in touchedLocales)
            {
                AddDraft(writtenId, locale);
            }
        }
    }

    private EntryInfo? KnownEntry(Guid id)
    {
        if (_known.TryGetValue(id, out var known))
        {
            return known;
        }
        if (_heads.TryGetValue(id, out var head) && _ctx.Schema.FindTypeOrAlias(head.Type) is { } type)
        {
            return new EntryInfo(type, head.SiteId, -1);
        }
        return null;
    }

    private async ValueTask CheckMoveAsync(int index, PlanStep step, CancellationToken ct)
    {
        var target = step.Move!;
        var key = KeyOf(target);
        if (key is not null)
        {
            NoteKey(index, "/move", key);
        }
        Guid? id = null;
        ProblemException? targetError = null;
        try
        {
            id = PlanExecutor.Target(target, k => _names.IdOf(k));
        }
        catch (ProblemException ex)
        {
            targetError = ex;
        }
        if (targetError is not null)
        {
            AddProblem(index, "/move", targetError);
        }
        var info = id is { } knownId ? KnownEntry(knownId) : null;
        if (info is null && id is { } missingMove && !_heads.ContainsKey(missingMove))
        {
            Add(index, "/move", "not_found", "entry", $"There is no entry '{missingMove}'.");
        }
        if (info is { } known && !known.Type.IsTreePage)
        {
            Add(index, "/move", "usage", "badInput", $"'{known.Type.Key}' entries aren't placed in a site's tree, so they can't be moved. Only tree pages (route pattern .Parent().Slug()) move; other pages follow their route pattern.");
        }
        var parent = TargetRef(index, step.Parent, "/parent", out var parentPath);
        var after = TargetRef(index, step.After, "/after", out _);
        var before = TargetRef(index, step.Before, "/before", out _);
        if (!parentPath)
        {
            CheckReferenceTarget(index, parent, "/parent");
        }
        CheckReferenceTarget(index, after, "/after");
        CheckReferenceTarget(index, before, "/before");
        if (step.Fields is not null)
        {
            await CheckFieldsDirectivesAsync(index, step, null, null, ct).ConfigureAwait(false);
        }
    }

    private async ValueTask CheckTargetStepAsync(int index, PlanStep step, string action, JsonNode target, CancellationToken ct)
    {
        var path = "/" + action;
        var key = KeyOf(target);
        if (key is not null)
        {
            NoteKey(index, path, key);
        }
        Guid? id = null;
        try
        {
            id = PlanExecutor.Target(target, k => _names.IdOf(k));
        }
        catch (ProblemException ex)
        {
            AddProblem(index, path, ex);
        }
        if (id is not { } targetId)
        {
            if (step.Fields is not null)
            {
                await CheckFieldsDirectivesAsync(index, step, null, null, ct).ConfigureAwait(false);
            }
            return;
        }
        // Apply refuses taking down an entry created in this changeset (or by this plan, before its steps run) before
        // it looks at drafts.
        if (_known.ContainsKey(targetId) || (_states.TryGetValue(targetId, out var created) && created.Fresh) || _layerCreated.Contains(targetId))
        {
            Add(index, path, "usage", "badInput", "The entry was created in this changeset, so there is nothing to take down.");
            return;
        }
        if (action == "delete" && _deleted.Contains(targetId))
        {
            // Applying the same delete again changes nothing.
            return;
        }
        var info = KnownEntry(targetId);
        if (info is null && !_heads.ContainsKey(targetId))
        {
            Add(index, path, "not_found", "entry", $"There is no entry '{targetId}'.");
        }
        if (action == "delete")
        {
            if (DraftedPart(targetId, action, step) is { } drafted)
            {
                Add(index, path, "usage", "badInput", DraftedMessage(drafted));
            }
            _deleted.Add(targetId);
            ForgetUnpublished(targetId);
        }
        else
        {
            if (step.Locale is not null && info is { } known)
            {
                if (!known.Type.HasVariants)
                {
                    Add(index, "/locale", "usage", "badInput", $"'{known.Type.Key}' has no localized fields, so it has no variants to unpublish. Leave out 'locale' to unpublish the entry.");
                }
                else
                {
                    try
                    {
                        _ = EntryLoader.CheckLocale(_ctx.Schema, known.SiteId, step.Locale);
                    }
                    catch (ProblemException ex)
                    {
                        AddProblem(index, "/locale", ex);
                    }
                }
            }
            if (DraftedPart(targetId, action, step) is { } drafted)
            {
                Add(index, path, "usage", "badInput", DraftedMessage(drafted));
            }
            MarkUnpublished(targetId, step.Locale);
        }
        if (step.Fields is not null)
        {
            await CheckFieldsDirectivesAsync(index, step, null, null, ct).ConfigureAwait(false);
        }
    }

    private string? DraftedPart(Guid id, string action, PlanStep step)
    {
        if (!_drafts.TryGetValue(id, out var drafts) || drafts.Count == 0)
        {
            return null;
        }
        _work += drafts.Count;
        if (action == "delete" || step.Locale is null)
        {
            if (drafts.Contains(PartRow.Invariant))
            {
                return PartRow.Invariant;
            }
            string? first = null;
            foreach (var locale in drafts)
            {
                if (first is null || string.CompareOrdinal(locale, first) < 0)
                {
                    first = locale;
                }
            }
            return first;
        }
        return drafts.Contains(step.Locale) ? step.Locale : null;
    }

    private static string DraftedMessage(string locale) =>
        $"The changeset drafts {(locale.Length == 0 ? "the entry's invariant part" : $"its '{locale}' variant")}, so it can't also take it down.";

    private EntryRef? TargetRef(int index, JsonNode? target, string path, out bool isPath)
    {
        isPath = target is JsonObject o && o["path"] is not null;
        if (target is null || isPath)
        {
            return null;
        }
        var key = KeyOf(target);
        if (key is not null)
        {
            NoteKey(index, path, key);
        }
        try
        {
            return new EntryRef(PlanExecutor.Target(target, k => _names.IdOf(k)));
        }
        catch (ProblemException ex)
        {
            AddProblem(index, path, ex);
            return null;
        }
    }

    /// <summary>A parent or neighbour entry must exist (in the plan's creates, or in the entries read in bulk).</summary>
    private void CheckReferenceTarget(int index, EntryRef? reference, string path)
    {
        if (reference is not { } target)
        {
            return;
        }
        if (_known.ContainsKey(target.Id) || _heads.ContainsKey(target.Id))
        {
            return;
        }
        Add(index, path, "not_found", "entry", $"There is no entry '{target.Id}'.");
    }

    private JsonObject NewSnapshot(PlanEntryState state, ContentTypeSchema type)
    {
        var snapshot = type.CreateDefaults();
        if (state.Snapshots.Values.FirstOrDefault() is { } existing)
        {
            foreach (var field in type.Fields.Where(f => !f.Localized))
            {
                _work++;
                if (existing.TryGetPropertyValue(field.Key, out var value) && value is not null)
                {
                    ChargeCopy(value);
                    snapshot[field.Key] = value.DeepClone();
                }
                else
                {
                    snapshot[field.Key] = null;
                }
            }
        }
        return snapshot;
    }

    private void ChargeCopy(JsonNode? node) => ChargeNodes(NodeCount(node));

    private void ChargeWalk(JsonNode? node, int walks = 1) => ChargeNodes(NodeCount(node) * walks);

    private void ChargeNodes(long nodes)
    {
        _work += nodes;
        _chargedNodes += nodes;
        if (_chargedNodes > _nodeBudget)
        {
            throw Fail.Usage(UsageReason.TooComplex,
                $"Checking the plan walked or copied more than {_nodeBudget} JSON nodes of the plan's values.",
                "Split the plan into smaller plans, or run 'aronia apply --dry-run' to check it while applying nothing.");
        }
    }

    private static long PlanNodeCount(PlanDocument plan)
    {
        long count = 1;
        foreach (var step in plan.Steps)
        {
            count++;
            count += NodeCount(step.Fields);
            count += NodeCount(step.Set) + NodeCount(step.Move) + NodeCount(step.Delete) + NodeCount(step.Unpublish);
            count += NodeCount(step.Parent) + NodeCount(step.After) + NodeCount(step.Before);
            if (step.Create is not null) count++;
            if (step.Key is not null) count++;
            if (step.Id is not null) count++;
            if (step.Site is not null) count++;
            if (step.Locale is not null) count++;
            if (step.Mode is not null) count++;
            if (step.PublishedAt is not null) count++;
            if (step.Visibility is not null) count += 1 + step.Visibility.Count;
        }
        if (plan.Changeset is not null)
        {
            count += 3 + (plan.Changeset.Description is not null ? 1 : 0) + (plan.Changeset.Id is not null ? 1 : 0);
        }
        return count;
    }

    private static long NodeCount(JsonNode? node)
    {
        if (node is null)
        {
            return 0;
        }
        long count = 0;
        var pending = new Stack<JsonNode>();
        pending.Push(node);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            count++;
            switch (current)
            {
                case JsonObject obj:
                    foreach (var (_, child) in obj)
                    {
                        if (child is not null)
                        {
                            pending.Push(child);
                        }
                    }
                    break;
                case JsonArray array:
                    foreach (var child in array)
                    {
                        if (child is not null)
                        {
                            pending.Push(child);
                        }
                    }
                    break;
            }
        }
        return count;
    }

    private async ValueTask<bool> ApplyFieldsToStateAsync(int index, PlanStep step, PlanEntryState state, string localeKey, ContentTypeSchema type, string? siteId, CancellationToken ct)
    {
        var current = state.Snapshots[localeKey];
        var touched = state.Touched[localeKey];
        var (updated, changed) = await ApplyFieldsAsync(index, step, type, siteId, current, state.Partial, touched, "/fields", ct).ConfigureAwait(false);
        state.Snapshots[localeKey] = updated;
        // Invariant fields changed in one locale's snapshot are the entry's in every locale.
        if (type.HasVariants && state.Snapshots.Count > 1)
        {
            foreach (var (otherLocale, other) in state.Snapshots.ToList())
            {
                if (otherLocale == localeKey)
                {
                    continue;
                }
                foreach (var field in type.Fields.Where(f => !f.Localized))
                {
                    _work++;
                    if (touched.Contains(field.Key))
                    {
                        ChargeCopy(updated[field.Key]);
                        other[field.Key] = updated[field.Key]?.DeepClone();
                    }
                }
            }
        }
        return changed;
    }

    private async ValueTask CheckFieldsDirectivesAsync(int index, PlanStep step, ContentTypeSchema? type, string? siteId, CancellationToken ct)
    {
        if (step.Fields is null || step.Fields.Count == 0)
        {
            return;
        }
        if (type is null)
        {
            _extraNotChecked.Add("field values and references in steps whose target entry has no readable type");
        }
        _ = await ApplyFieldsAsync(index, step, type, siteId, type?.CreateDefaults() ?? [], true, [], "/fields", ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Expands <c>$asset</c> values, resolves <c>$key</c>s and Markdown key links, then normalises each top-level field
    /// with the same <see cref="ValueNormalizer"/> and <see cref="Drafts.Prepare"/> apply uses, collecting every field's
    /// problem rather than stopping at the first.
    /// </summary>
    private async ValueTask<(JsonObject Snapshot, bool Changed)> ApplyFieldsAsync(int index, PlanStep step, ContentTypeSchema? type, string? siteId, JsonObject current,
        bool partial, HashSet<string> touched, string fieldBase, CancellationToken ct)
    {
        if (step.Fields is null || step.Fields.Count == 0)
        {
            return (current, false);
        }
        var changed = false;
        var fields = step.Fields;
        // `$key` references in the values, recorded before they are turned into ids (for keys no step defines).
        foreach (var (key, value) in fields)
        {
            FindKeys(index, value, $"{fieldBase}/{Escape(key)}");
        }
        var snapshot = current;
        long? snapshotNodes = null;
        var structural = false;
        var expanded = ExpandAssets(index, fields, fieldBase, out var failedFields);
        if (expanded is not JsonObject expandedFields)
        {
            return (snapshot, false);
        }
        // Group by the top-level field a patch path starts in, so each field's problems are collected on their own.
        var groups = new List<(string Top, List<(string Key, JsonNode? Value)> Entries)>();
        var byTop = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (key, value) in expandedFields)
        {
            var top = EntryWrites.TopField(key);
            if (!byTop.TryGetValue(top, out var at))
            {
                at = groups.Count;
                byTop[top] = at;
                groups.Add((top, []));
            }
            groups[at].Entries.Add((key, value));
        }
        foreach (var (top, entries) in groups)
        {
            _work += entries.Count;
            if (failedFields.Contains(top))
            {
                continue;
            }
            var groupPointer = $"{fieldBase}/{Escape(top)}";
            var group = new JsonObject();
            foreach (var (key, value) in entries)
            {
                group[key] = value?.DeepClone();
            }
            if (type is not null && partial && entries.Any(e => e.Key != e.Key.Split('.', '[')[0]))
            {
                if (type.FindField(top) is null)
                {
                    var path = entries[0].Key;
                    AddProblem(index, groupPointer, Fail.Usage(UsageReason.UnknownField, $"'{type.Key}' has no field '{top}'.",
                        $"'{type.Key}' has the fields: {string.Join(", ", type.Fields.Select(f => f.Key))}.",
                        [new ProblemError("/fields/" + path, "unknownField", $"'{type.Key}' has no field '{top}'")]), mapFields: fieldBase);
                }
                else
                {
                    // A nested path into a field that exists needs the stored value it addresses; without reading stored entries it can't be checked.
                    _extraNotChecked.Add("nested field paths on entries whose stored values aren't read");
                }
                continue;
            }
            var linkKeys = new HashSet<string>(StringComparer.Ordinal);
            JsonNode? resolved;
            try
            {
                resolved = PlanExecutor.ResolveKeys(group, key => _names.IdOf(key), _names, null, linkKeys);
            }
            catch (ProblemException ex)
            {
                AddProblem(index, groupPointer, ex);
                continue;
            }
            foreach (var linkKey in linkKeys)
            {
                _work++;
                if (!_definedKeys.Contains(linkKey))
                {
                    NoteKey(index, groupPointer, linkKey);
                }
            }
            if (type is null)
            {
                continue;
            }
            var simpleField = type.FindField(top) is { } topField && IsSimpleField(topField.Kind);
            if (!simpleField)
            {
                structural = true;
            }
            // A simple field's value is all Prepare needs: copying only it avoids walking the whole snapshot's
            // components for keys and nested values. Whatever Prepare walks (its two component-key walks) and copies
            // (a nested patch's view) is charged before it runs, so repeated large-field work stops with tooComplex.
            JsonObject prepareSnapshot;
            if (simpleField)
            {
                prepareSnapshot = new JsonObject();
                if (snapshot.TryGetPropertyValue(top, out var oldValue))
                {
                    ChargeCopy(oldValue);
                    prepareSnapshot[top] = oldValue?.DeepClone();
                }
            }
            else
            {
                prepareSnapshot = snapshot;
            }
            if (simpleField)
            {
                ChargeWalk(prepareSnapshot, 3);
            }
            else
            {
                snapshotNodes ??= NodeCount(snapshot);
                ChargeNodes(snapshotNodes.Value * 3);
                if (entries.Select(e => e.Key).ToHashSet(StringComparer.Ordinal) is { Count: > 1 } paths && paths.Any(p => Drafts.Outers(p, paths).Count > 0))
                {
                    ChargeNodes(snapshotNodes.Value);
                }
            }
            var normalizer = new ValueNormalizer(_ctx.Schema)
            {
                MaxRichTextNodes = _ctx.RichText.MaxNodes,
                MarkdownKeys = key => _names.IdOf(key),
                Unknown = UnknownFields.For(_ctx.Schema, type, prepareSnapshot, null),
            };
            IReadOnlyList<PreparedChange> changes;
            try
            {
                changes = Drafts.Prepare(type, prepareSnapshot, (JsonObject)resolved!, null, normalizer);
            }
            catch (ProblemException ex)
            {
                AddProblem(index, groupPointer, ex, mapFields: fieldBase);
                continue;
            }
            touched.Add(top);
            foreach (var change in changes)
            {
                touched.Add(EntryWrites.TopField(change.Path));
            }
            if (changes.Count > 0)
            {
                // Copy only the top-level fields this group changes, not the whole entry: many sets on one large entry
                // stay linear in the fields they touch. Charge what is copied, so an unavoidable large copy is bounded.
                var affected = new HashSet<string>(StringComparer.Ordinal);
                foreach (var change in changes)
                {
                    affected.Add(EntryWrites.TopField(change.Path));
                }
                foreach (var field in affected)
                {
                    _work++;
                }
                var temp = new JsonObject();
                foreach (var field in affected)
                {
                    if (snapshot.TryGetPropertyValue(field, out var value))
                    {
                        snapshot.Remove(field);
                        temp[field] = value;
                    }
                }
                var oldNodes = NodeCount(temp);
                ChargeNodes(oldNodes);
                var outcome = Drafts.Apply(temp, changes);
                if (snapshotNodes is not null)
                {
                    snapshotNodes += NodeCount(outcome.Snapshot) - oldNodes;
                }
                changed |= outcome.ChangedFields.Count > 0;
                foreach (var problem in EntryWrites.ReadOnlyProblems(_ctx.Schema, type, temp, outcome.Snapshot, outcome.ChangedFields))
                {
                    AddProblem(index, "/fields", problem, mapFields: fieldBase);
                }
                foreach (var field in affected)
                {
                    if (outcome.Snapshot.TryGetPropertyValue(field, out var value))
                    {
                        outcome.Snapshot.Remove(field);
                        snapshot[field] = value;
                    }
                    else
                    {
                        snapshot.Remove(field);
                    }
                }
            }
            foreach (var reference in normalizer.References)
            {
                var pointer = MapPointer(reference.Pointer, fieldBase);
                _pending.Add(new PendingRef(index, siteId, pointer, reference with { Pointer = pointer }));
            }
            foreach (var blob in normalizer.Blobs)
            {
                _extraNotChecked.Add("uploaded blobs: whether $asset and blob values name uploaded files");
            }
        }
        // Component keys are unique within each part of the entry, as a write checks. A scalar field adds none, so the
        // walk over the part's components is skipped unless the step touches a component-carrying field.
        if (type is not null && structural)
        {
            snapshotNodes ??= NodeCount(snapshot);
            ChargeNodes(snapshotNodes.Value * 2);
            try
            {
                ComponentKeys.CheckUnique(_ctx.Schema, type.Invariant, snapshot);
                ComponentKeys.CheckUnique(_ctx.Schema, type.Variant, snapshot);
            }
            catch (ProblemException ex)
            {
                AddProblem(index, "/fields", ex);
            }
        }
        return (snapshot, changed);
    }

    private JsonNode? ExpandAssets(int index, JsonObject fields, string fieldBase, out HashSet<string> failedFields)
    {
        var failed = new HashSet<string>(StringComparer.Ordinal);
        var node = Walk(fields, fieldBase, null);
        failedFields = failed;
        return node;

        JsonNode? Walk(JsonNode? value, string pointer, string? top)
        {
            switch (value)
            {
                case JsonObject o when o.ContainsKey("$asset"):
                {
                    PlanExecutor.AssetValue asset;
                    try
                    {
                        asset = PlanExecutor.AssetValues(o).First();
                    }
                    catch (ProblemException ex)
                    {
                        AddProblem(index, pointer, ex, mapFields: fieldBase);
                        if (top is not null)
                        {
                            failed.Add(top);
                        }
                        return o.DeepClone();
                    }
                    Guid assetId;
                    try
                    {
                        assetId = PlanExecutor.AssetId(asset.Sha256, key => _names.IdOf(key));
                    }
                    catch (ProblemException ex)
                    {
                        AddProblem(index, pointer, ex, mapFields: fieldBase);
                        if (top is not null)
                        {
                            failed.Add(top);
                        }
                        assetId = Guid.NewGuid();
                        _unknownAssetTypes.Add(assetId);
                        return JsonValue.Create(assetId.ToString());
                    }
                    ContentTypeSchema? assetType = null;
                    if (asset.Type is { } named)
                    {
                        try
                        {
                            assetType = PlanExecutor.CheckAssetType(_ctx.Schema, named);
                        }
                        catch (ProblemException ex)
                        {
                            AddProblem(index, pointer + "/type", ex, mapFields: fieldBase);
                            _unknownAssetTypes.Add(assetId);
                        }
                    }
                    if (assetType is not null)
                    {
                        _allHeads[assetId] = new EntryHead(assetId, assetType.Key, null, "active", CreatedIn: _layer);
                        _known.TryAdd(assetId, new EntryInfo(assetType, null, index));
                        var assetFields = (JsonObject)asset.Fields.DeepClone();
                        assetFields["blob"] = new JsonObject { ["sha256"] = asset.Sha256, ["name"] = asset.Name };
                        var current = assetType.CreateDefaults();
                        var touched = new HashSet<string>(StringComparer.Ordinal);
                        _ = ApplyFieldsAsync(index, new PlanStep { Fields = assetFields }, assetType, null, current, true, touched, pointer, CancellationToken.None).GetAwaiter().GetResult();
                    }
                    else if (asset.Type is null)
                    {
                        _unknownAssetTypes.Add(assetId);
                        _extraNotChecked.Add("asset types of $asset values without a type (they follow the uploaded blob's media kind)");
                    }
                    else
                    {
                        _unknownAssetTypes.Add(assetId);
                    }
                    return JsonValue.Create(assetId.ToString());
                }
                case JsonObject o:
                    return new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, Walk(p.Value, pointer + "/" + Escape(p.Key), top ?? p.Key.Split('.', '[')[0]))));
                case JsonArray a:
                {
                    var result = new JsonArray();
                    for (var i = 0; i < a.Count; i++)
                    {
                        result.Add(Walk(a[i], pointer + "/" + i, top));
                    }
                    return result;
                }
                default:
                    return value?.DeepClone();
            }
        }
    }

    private void FindKeys(int index, JsonNode? value, string pointer)
    {
        switch (value)
        {
            case JsonObject o when o.Count == 1 && PlanExecutor.TryString(o["$key"], out var key):
                if (!_definedKeys.Contains(key))
                {
                    NoteKey(index, pointer, key);
                }
                break;
            case JsonObject o:
                foreach (var (k, v) in o)
                {
                    FindKeys(index, v, pointer + "/" + Escape(k));
                }
                break;
            case JsonArray a:
                for (var i = 0; i < a.Count; i++)
                {
                    FindKeys(index, a[i], pointer + "/" + i);
                }
                break;
        }
    }

    private void NoteKey(int index, string path, string key)
    {
        if (_definedKeys.Contains(key))
        {
            return;
        }
        var full = StepPath(index, path);
        if (!_unresolvedSeen.Add((index, full, key)))
        {
            return;
        }
        Guid? id = null;
        try
        {
            id = _names.IdOf(key);
        }
        catch (ProblemException)
        {
            // No namespace (or the same duplicate key): already a problem of its own.
        }
        _unresolved.Add(new PlanCheckUnresolvedKey(index, full, key, id));
    }

    private static string? KeyOf(JsonNode? target) =>
        target is JsonObject o && o.Count == 1 && PlanExecutor.TryString(o["$key"], out var key) ? key : null;

    private void CheckFinalStates()
    {
        foreach (var (id, state) in _states)
        {
            if (state.Snapshots.Count == 0)
            {
                continue;
            }
            // The invariant part is checked once (its fields are the entry's in every locale), each variant once.
            var first = state.Snapshots.First();
            var firstTouched = state.Touched.GetValueOrDefault(first.Key) ?? [];
            (int Step, PlanStep StepObj) firstLast = state.Last.TryGetValue(first.Key, out var at) ? at : (0, _plan.Steps.Count > 0 ? _plan.Steps[0] : new PlanStep());
            AddIssues(state.Type.Invariant, first.Value, firstTouched, state.Partial, firstLast.Step);
            if (state.Type.HasVariants)
            {
                foreach (var (localeKey, snapshot) in state.Snapshots)
                {
                    var touched = state.Touched.GetValueOrDefault(localeKey) ?? [];
                    (int Step, PlanStep StepObj) last = state.Last.TryGetValue(localeKey, out var variantAt) ? variantAt : firstLast;
                    AddIssues(state.Type.Variant, snapshot, touched, state.Partial, last.Step);
                }
            }
        }
    }

    private void CheckState(JsonObject snapshot, ContentTypeSchema type, HashSet<string> touched, bool partial, int step, PlanStep stepObj)
    {
        AddIssues(type.Invariant, snapshot, touched, partial, step);
        if (type.HasVariants)
        {
            AddIssues(type.Variant, snapshot, touched, partial, step);
        }
    }

    private void AddIssues(IFieldSet set, JsonObject snapshot, HashSet<string> touched, bool partial, int step)
    {
        foreach (var issue in FieldValues.Check(set, snapshot, _ctx.Schema, _ctx.Patterns))
        {
            if (partial && !touched.Contains(TopFieldOfIssue(issue.Path)))
            {
                continue;
            }
            AddIssue(step, issue.Path, issue);
        }
    }

    private async ValueTask CheckReferencesAsync(CancellationToken ct)
    {
        var missing = _pending.Select(p => Guid.Parse((string)p.Reference.Node["id"]!)).Where(id => !_allHeads.ContainsKey(id)).Distinct().ToList();
        if (missing.Count > 0)
        {
            foreach (var (id, head) in await _ctx.Content.GetEntryHeadsAsync(missing, ct).ConfigureAwait(false))
            {
                if (_ctx.Actor.ReadsSite(head.SiteId))
                {
                    _allHeads[id] = head;
                }
            }
        }
        foreach (var pending in _pending)
        {
            var id = Guid.Parse((string)pending.Reference.Node["id"]!);
            if (_unknownAssetTypes.Contains(id))
            {
                continue;
            }
            try
            {
                Aronia.Content.ReferenceResolver.Check(pending.Reference, _allHeads, _layer, pending.SiteId);
            }
            catch (ProblemException ex)
            {
                AddProblem(pending.Step, pending.Path, ex, mapFields: "/fields");
            }
        }
    }

    private void AddIssue(int step, string pointer, FieldIssue issue)
    {
        var path = StepPath(step, MapPointer(pointer, "/fields"));
        Add(step, path, "validation", issue.Code, issue.Message, publishOnly: true, fullPath: true);
    }

    private void AddProblem(int? step, string? path, ProblemException ex, bool publishOnly = false, string mapFields = "/fields")
    {
        var detail = ex.Problem.Detail ?? ex.Problem.Title;
        var code = ex.Problem.Code.WireName();
        if (ex.Problem.Errors.Count > 0)
        {
            foreach (var error in ex.Problem.Errors)
            {
                var mapped = MapPointer(error.Pointer, mapFields);
                var full = step is int s && !mapped.StartsWith("/steps/", StringComparison.Ordinal) && !mapped.StartsWith("/plan/", StringComparison.Ordinal)
                    ? StepPath(s, mapped)
                    : mapped.StartsWith("/plan/", StringComparison.Ordinal) ? mapped["/plan".Length..] : mapped;
                Add(step ?? StepOf(full), full, code, error.Code ?? ex.Problem.Reason ?? "", error.Message is { Length: > 0 } m ? m : detail, publishOnly, fullPath: true);
            }
        }
        else
        {
            var fallback = path ?? "";
            var full = step is int s && !fallback.StartsWith("/steps/", StringComparison.Ordinal) && !fallback.StartsWith("/plan/", StringComparison.Ordinal)
                ? StepPath(s, fallback)
                : fallback.StartsWith("/plan/", StringComparison.Ordinal) ? fallback["/plan".Length..] : fallback;
            Add(step ?? StepOf(full), full, code, ex.Problem.Reason ?? "", detail, publishOnly, fullPath: true);
        }
    }

    private void Add(int? step, string path, string code, string reason, string message, bool publishOnly = false, bool fullPath = false)
    {
        var full = fullPath ? path : StepPath(step, path);
        var actualStep = step ?? StepOf(full);
        if (!_problemSeen.Add($"{actualStep}|{full}|{code}|{reason}|{message}"))
        {
            return;
        }
        _work++;
        _problems.Add(new PlanCheckProblem(actualStep, full, code, reason, message, publishOnly));
    }

    private static string StepPath(int? step, string pointer) =>
        step is { } s && !pointer.StartsWith("/steps/", StringComparison.Ordinal) && !pointer.StartsWith("/plan/", StringComparison.Ordinal)
            ? $"/steps/{s}{pointer}"
            : pointer;

    private static int? StepOf(string pointer)
    {
        if (!pointer.StartsWith("/steps/", StringComparison.Ordinal))
        {
            return null;
        }
        var rest = pointer["/steps/".Length..];
        var slash = rest.IndexOf('/');
        var token = slash < 0 ? rest : rest[..slash];
        return int.TryParse(token, out var step) ? step : null;
    }

    private static string MapPointer(string pointer, string fieldBase)
    {
        if (pointer == "/fields" || pointer.StartsWith("/fields/", StringComparison.Ordinal))
        {
            return fieldBase + pointer["/fields".Length..];
        }
        if (pointer == "/set")
        {
            return fieldBase;
        }
        if (pointer.StartsWith("/set/", StringComparison.Ordinal))
        {
            return $"{fieldBase}/{pointer["/set/".Length..]}";
        }
        return pointer;
    }

    private static string Escape(string key) => key.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    private static string TopFieldOfIssue(string pointer)
    {
        var path = pointer.StartsWith("/fields/", StringComparison.Ordinal) ? pointer["/fields/".Length..] : pointer.TrimStart('/');
        var end = path.IndexOfAny(['/', '.', '[']);
        return end < 0 ? path : path[..end];
    }
}
