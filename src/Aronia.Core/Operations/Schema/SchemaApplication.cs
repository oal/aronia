using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Json;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Schema;

/// <summary>The environment's rules for schema plans (docs/spec/09-security.md#environments-and-policies).</summary>
public interface ISchemaPolicy
{
    /// <summary>
    /// A development environment: destructive steps apply when the apply asks for them (<c>allowDestructive</c>).
    /// Elsewhere they also need a person's approval of the plan (<c>schema.approve</c>, bound to its hash).
    /// </summary>
    bool IsDevelopment { get; }
}

/// <summary>The default schema policy: production-like unless told it is development.</summary>
public sealed class SchemaPolicy(bool development = false) : ISchemaPolicy
{
    public bool IsDevelopment { get; } = development;
}

/// <summary>The rule for destructive steps, the same for every surface (startup, schema.apply over HTTP, the CLI).</summary>
internal static class SchemaRules
{
    /// <summary>
    /// A plan's hash: the manifests it goes from and to, and each step (kind, what it names, its description and whether
    /// it is destructive). What a person approves and <c>schema.apply</c>'s <c>plan</c> names; its analysis (how many entries
    /// a step affects, and what removing a site would remove now) isn't part of it.
    /// </summary>
    public static string PlanHash(SchemaPlan plan)
    {
        var text = new System.Text.StringBuilder().Append(plan.FromHash).Append("->").Append(plan.ToHash).Append('\n');
        foreach (var step in plan.Steps)
        {
            text.Append(step.Kind).Append('|').Append(step.Site).Append('|').Append(step.Type).Append('|').Append(step.Field).Append('|').Append(step.Object).Append('|')
                .Append(step.From).Append('|').Append(step.Destructive).Append('|').Append(step.StableDescription ?? step.Description);
            if (step.Group is not null)
            {
                // Appended only for group steps, so the hashes of plans without them (approvals already given) stay as they were.
                text.Append("|g:").Append(step.Group);
            }
            text.Append('\n');
        }
        return "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ToString())));
    }

    /// <summary>
    /// The plan as a confirm token binds to it: as the dry run showed it, but a site's removal by what decides it, as in
    /// <see cref="PlanHash"/> (whatever its counts say, applying it removes everything of the site, and its refusals are
    /// checked again when it applies).
    /// </summary>
    public static SchemaPlan Bound(SchemaPlan plan) =>
        plan with
        {
            Steps = [.. plan.Steps.Select(s => s.StableDescription is { } stable
                ? s with { Description = stable, Affected = [], AffectedCount = null, Removal = s.Removal is null ? null : new SiteRemoval { Locales = s.Removal.Locales } }
                : s)],
        };

    /// <summary>Where a person approves a schema plan in a browser (M8-C serves it), relative to the host.</summary>
    public static string ApprovalPath(string planHash) => "/admin/schema/plans/" + Uri.EscapeDataString(planHash);

    public static async ValueTask CheckDestructiveAsync(OperationContext ctx, ISchemaPolicy policy, SchemaPlan plan, bool requested, string? approvedPlan, CancellationToken ct,
        bool lockAccess = true)
    {
        var destructive = plan.Steps.Where(s => s.Destructive).ToList();
        if (destructive.Count == 0)
        {
            return;
        }
        var list = string.Join("; ", destructive.Select(s => s.Description));
        var errors = destructive.Select(s => new ProblemError($"/plan/steps/{IndexOf(plan.Steps, s)}", "destructive", s.Description)).ToList();
        var hash = PlanHash(plan);
        if (!requested)
        {
            throw Fail.NeedsConfirmation(NeedsConfirmationReason.DestructiveSteps, "The schema plan removes data",
                $"The schema plan has destructive steps: {list}.",
                policy.IsDevelopment
                    ? "Review them, then apply with allowDestructive: true (aronia schema apply --allow-destructive)."
                    : $"Review them, have a person approve the plan (schema.approve, on {ApprovalPath(hash)}), then apply it with allowDestructive: true and plan: \"{hash}\" (aronia schema apply --plan {hash}).",
                errors);
        }
        if (policy.IsDevelopment)
        {
            return;
        }
        // Outside development destructive steps run only as an approved plan (docs/spec/04-schema.md#applying-plans):
        // a person's approval of exactly this plan's hash, from an approver who can still apply schema plans.
        var extensions = new System.Text.Json.Nodes.JsonObject { ["planHash"] = hash, ["approvalPath"] = ApprovalPath(hash) };
        if (approvedPlan is not null && approvedPlan != hash)
        {
            throw Fail.Conflict(ConflictReason.ApprovalStale, $"The approved plan ({approvedPlan}) isn't the plan any more: it is {hash} now.",
                "Review the plan again and have a person approve its current hash.", extensions: extensions);
        }
        if (await ctx.Session.Schema.GetSchemaApprovalAsync(hash, ct).ConfigureAwait(false) is { } approval)
        {
            try
            {
                var approver = await Access.StoredActors.RecheckAsync(ctx.Session, ctx.Access, approval.Approver, ctx.Now, ct, lockAccess).ConfigureAwait(false);
                if (approver.HasPermission(Access.Permissions.SchemaApply))
                {
                    ctx.Observe("schema.approval", hash);
                    return;
                }
            }
            catch (ProblemException ex) when (!Fail.IsBusy(ex))
            {
                // The approver can't act any more: the approval doesn't count.
            }
        }
        if ((await ctx.Session.Schema.GetSchemaApprovalsFromAsync(plan.FromHash, ct).ConfigureAwait(false)).Count > 0)
        {
            throw Fail.Conflict(ConflictReason.ApprovalStale, $"A plan from this schema was approved, but not this one ({hash}), or its approver can't approve any more: {list}.",
                "Review the plan again and have a person approve its current hash.", extensions: extensions);
        }
        throw Fail.Refused(RefusedReason.ApprovalRequired, $"Outside development destructive schema steps apply only as a plan a person approved: {list}.",
            $"Have a person approve the plan on {ApprovalPath(hash)} (schema.approve), then apply it with allowDestructive: true and plan: \"{hash}\".",
            null, extensions);
    }

    public static int IndexOf(IReadOnlyList<SchemaStep> steps, SchemaStep step)
    {
        for (var i = 0; i < steps.Count; i++)
        {
            if (ReferenceEquals(steps[i], step))
            {
                return i;
            }
        }
        return -1;
    }
}

/// <summary>
/// What a plan's steps affect in stored content, read before it is applied: published values new rules would refuse,
/// entries a singleton or tree rule would conflict with, live entries of a type being retired, and whether a prune
/// removes anything. Steps that can't apply because of what is stored are marked unsupported, with the entries named.
/// </summary>
internal static class SchemaAnalysis
{
    /// <summary>How many affected entries a step lists.</summary>
    public const int Sample = 20;

    private const int Page = 500;

    /// <summary>How many of the entries that keep an index from being made its step's description names: what a host that can't start says.</summary>
    private const int Named = 5;

    /// <param name="plan">The plan with the indexes it repairs (<see cref="RepairIndexesAsync"/>), which stored values can be too long for as well.</param>
    public static async ValueTask<SchemaPlan> AnalyzeAsync(OperationContext ctx, SchemaPlan plan, ContentSchema? applied, ContentSchema code, CancellationToken ct)
    {
        if (applied is null)
        {
            return plan;
        }
        // Judged only where the plan can otherwise run: what it can't read it couldn't compute from either.
        var uncomputed = plan.Steps.All(s => s.Supported) ? await UncomputedAsync(ctx, plan, code, ct).ConfigureAwait(false) : new UncomputedEntries();
        var tooLong = await TooLongToIndexAsync(ctx, plan, applied, code, ct).ConfigureAwait(false);
        if (uncomputed.IsEmpty && tooLong.Count == 0 && plan.Steps.All(s => s.Check == SchemaCheck.None))
        {
            return plan;
        }
        var refused = await RefusedValuesAsync(ctx, plan, applied, code, ct).ConfigureAwait(false);
        var steps = new List<SchemaStep>();
        foreach (var step in plan.Steps)
        {
            if (step.Check == SchemaCheck.FormerMember && !await HasFormerMemberAsync(ctx, plan, step, applied, code, ct).ConfigureAwait(false))
            {
                continue;
            }
            if (step.Check == SchemaCheck.FormerType && !await HasFormerTypeAsync(ctx, step, applied, ct).ConfigureAwait(false))
            {
                continue;
            }
            if (tooLong.TryGetValue(step, out var entries))
            {
                steps.Add(TooLong(step, entries.Fields, entries.Entries, entries.Advice));
                continue;
            }
            var analyzed = step.Check is SchemaCheck.None or SchemaCheck.FormerType or SchemaCheck.FormerMember
                ? step
                : await AnalyzeAsync(ctx, plan, step, refused.GetValueOrDefault(step), applied, code, ct).ConfigureAwait(false);
            if (step.MatchedLists.Count > 0)
            {
                analyzed = await AnalyzeMatchedListsAsync(ctx, plan, analyzed, code, ct).ConfigureAwait(false);
            }
            steps.Add(analyzed);
        }
        return Refuse(plan with { Steps = steps }, uncomputed, code, reroutes: false);
    }

    /// <summary>
    /// The plan with every type whose computed values couldn't be computed refused at the first step that projects it, those of one
    /// step together. A type no step is known to project (a page moved by another type's reroute) is refused all the same.
    /// </summary>
    public static SchemaPlan Refuse(SchemaPlan plan, UncomputedEntries uncomputed, ContentSchema code, bool reroutes)
    {
        if (uncomputed.IsEmpty)
        {
            return plan;
        }
        var steps = plan.Steps.ToList();
        foreach (var at in uncomputed.Types.Order(StringComparer.Ordinal).GroupBy(StepOf).ToList())
        {
            steps[at.Key] = uncomputed.Refuse(steps[at.Key], [.. at]);
        }
        return plan with { Steps = steps };

        int StepOf(string type)
        {
            var at = steps.FindIndex(s => UncomputedEntries.Projects(s, code.FindType(type)!, reroutes));
            if (at < 0)
            {
                at = steps.FindIndex(s => s.Actions.Any(a => a.Kind is SchemaActionKind.RerouteType or SchemaActionKind.RerouteSite));
            }
            return Math.Max(at, 0);
        }
    }

    /// <summary>
    /// The published entries whose computed values would throw where the plan builds their documents again, read as applying it reads
    /// them (#704). Pages that are only routed again aren't here: which of them are written is known when they are.
    /// </summary>
    private static async ValueTask<UncomputedEntries> UncomputedAsync(OperationContext ctx, SchemaPlan plan, ContentSchema code, CancellationToken ct)
    {
        var uncomputed = new UncomputedEntries();
        var before = ctx.Schema;
        ctx.Schema = code;
        try
        {
            foreach (var type in code.Types.Where(t => t.CanBeEntry && t.Computed.Count > 0 && plan.Steps.Any(s => UncomputedEntries.Projects(s, t, reroutes: false))))
            {
                var stored = StoredKey(plan, type.Key);
                for (Guid? after = null; ;)
                {
                    var ids = await ctx.Content.GetEntryIdsAsync(stored, EntryScope.Active, after, Page, ct).ConfigureAwait(false);
                    foreach (var (entry, fields) in await ProjectedFieldsAsync(ctx, plan, code, type, ids, ct).ConfigureAwait(false))
                    {
                        ct.ThrowIfCancellationRequested();
                        uncomputed.Project(ctx, type, fields, entry);
                    }
                    if (ids.Count < Page)
                    {
                        break;
                    }
                    after = ids[^1];
                }
            }
        }
        finally
        {
            ctx.Schema = before;
        }
        return uncomputed;
    }

    /// <summary>
    /// The published fields of these entries of a type as applying the plan would project them, one set for each published document: what the type's
    /// computed getters are given. <paramref name="ctx"/> reads with <paramref name="code"/>.
    /// </summary>
    public static async ValueTask<IReadOnlyList<(Guid Entry, JsonObject Fields)>> ProjectedFieldsAsync(OperationContext ctx, SchemaPlan plan, ContentSchema code,
        ContentTypeSchema type, IReadOnlyList<Guid> ids, CancellationToken ct)
    {
        var gainsVariants = plan.Steps.Any(s => s.Actions.Any(a => a.Kind == SchemaActionKind.CreateVariants && a.Type == type.Key));
        var inputs = await ctx.Content.GetEntryInputsAsync(ids, ct).ConfigureAwait(false);
        var projected = new List<(Guid, JsonObject)>();
        // In id order, as the ids are, so that "the first that threw" is the same entry each time.
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            if (!inputs.TryGetValue(id, out var input) || input.Entry.CreatedIn is not null)
            {
                continue;
            }
            // Its type may be stored under an earlier key still.
            var entry = EntryLoader.Load(ctx, input with { Entry = input.Entry with { Type = type.Key } }, null);
            foreach (var key in Publishing.DocumentKeys(code, entry.Entry))
            {
                // A variant the plan makes is published where the invariant part is.
                if (entry.IsLive(key.Locale) || (gainsVariants && entry.Invariant.Published is not null && !entry.Variants.ContainsKey(key.Locale)))
                {
                    projected.Add((id, type.Upgrade(Publishing.PublishedValues(entry, key.Locale))));
                }
            }
        }
        return projected;
    }

    /// <summary>What helps where an editor can still change the values.</summary>
    private const string Shorten = "shorten it and publish them first, on a host with the model that is applied now";

    /// <summary>A step whose index can't hold what some entries have, which names them: the host that says so may be one that doesn't start.</summary>
    private static SchemaStep TooLong(SchemaStep step, IEnumerable<string> fields, IReadOnlyCollection<Guid> entries, IEnumerable<string> advice)
    {
        var result = Affected(step, entries);
        var more = result.AffectedCount > Named ? $" and {result.AffectedCount - Named} more" : "";
        return Refused(result, $"an index holds at most {FieldValues.MaxIndexedBytes} bytes of text, and these entries have more in {string.Join(", ", fields.Select(f => $"'{f}'"))}: " +
            $"{string.Join(", ", result.Affected.Take(Named))}{more}; {string.Join("; ", advice)}");
    }

    /// <summary>
    /// For each step that makes an index of a text field, the entries whose published value it couldn't hold
    /// (<see cref="FieldValues.MaxIndexedBytes"/>), whether their field is retired or not. Drafts aren't in the index: publishing refuses theirs.
    /// The index is made of the documents as they are before the plan projects them again, so a computed value that had the field's key counts too.
    /// </summary>
    private static async ValueTask<Dictionary<SchemaStep, (SortedSet<string> Fields, HashSet<Guid> Entries, SortedSet<string> Advice)>> TooLongToIndexAsync(OperationContext ctx, SchemaPlan plan, ContentSchema applied, ContentSchema code, CancellationToken ct)
    {
        var tooLong = new Dictionary<SchemaStep, (SortedSet<string> Fields, HashSet<Guid> Entries, SortedSet<string> Advice)>(ReferenceEqualityComparer.Instance);
        var indexed = plan.Steps.SelectMany(s => s.Actions.Where(a => a.Kind == SchemaActionKind.CreateIndex && !a.SortKeyIndex)
                .Select(a => (Step: s, Type: code.FindType(a.Type!)!, Field: a.Field!)))
            .Where(i => i.Type.CanBeEntry && i.Type.FindField(i.Field) is { IndexesText: true })
            .GroupBy(i => i.Type);
        foreach (var type in indexed)
        {
            var steps = type.ToLookup(i => i.Type.FindField(i.Field)!, i => i.Step);
            var was = applied.FindType(StoredKey(plan, type.Key.Key));
            foreach (var field in steps.Select(s => s.Key).Where(f => was?.Computed.Any(c => c.Key == f.Key) == true))
            {
                foreach (var entry in await ctx.Content.GetEntriesWithLongTextAsync(was!.Key, field.Key, FieldValues.MaxIndexedBytes, ct).ConfigureAwait(false))
                {
                    Add(field, entry, $"'{field.Key}' is a computed value there: leave {field.ValueIndexAttributes} off the new field in this deploy, and add what you left off in the next");
                }
            }
            await foreach (var page in PublishedValuesAsync(ctx, plan, code, type.Key, [.. steps.Select(s => s.Key)], ct).ConfigureAwait(false))
            {
                foreach (var value in page.Where(v => v.Value is JsonValue text && text.TryGetValue<string>(out var written) && FieldValues.IsTooLongToIndex(written)))
                {
                    Add(value.Field, value.Entry, was is not null && type.Key.EarlierField(value.Field, was) is { Retired: true }
                        ? $"'{value.Field.Key}' is retired, so nobody can shorten it: leave {value.Field.ValueIndexAttributes} off it"
                        : Shorten);
                }
            }

            void Add(FieldSchema field, Guid entry, string advice)
            {
                foreach (var step in steps[field])
                {
                    var found = tooLong.TryGetValue(step, out var known) ? known : tooLong[step] = (new SortedSet<string>(StringComparer.Ordinal), [], new SortedSet<string>(StringComparer.Ordinal));
                    found.Fields.Add(field.Key);
                    found.Entries.Add(entry);
                    found.Advice.Add(advice);
                }
            }
        }
        return tooLong;
    }

    /// <summary>The key a type's entries are stored under before the plan applies (its earlier key when the plan renames it).</summary>
    public static string StoredKey(SchemaPlan plan, string type) =>
        plan.Steps.FirstOrDefault(s => s.Kind == SchemaStepKind.Rename && s.Type == type && s.Field is null && s.Check != SchemaCheck.FormerType)?.From ?? type;

    private static async ValueTask<SchemaStep> AnalyzeAsync(OperationContext ctx, SchemaPlan plan, SchemaStep step, IReadOnlyCollection<Guid>? refused, ContentSchema applied, ContentSchema code, CancellationToken ct)
    {
        if (step is { Object: not null, Check: SchemaCheck.Values or SchemaCheck.Required })
        {
            return Affected(step, refused ?? []);
        }
        if (step.Object is not null)
        {
            // A plain object type's field: stored wherever the object is, in every type that holds it.
            return await HoldsRemovedAsync(ctx, plan, step, applied, null, ct).ConfigureAwait(false) ? step : step with { Destructive = false, Description = step.Description + " (no stored values, so nothing is removed)" };
        }
        if (step.Check == SchemaCheck.GroupInUse)
        {
            // A group content still names can't go: its content would read as if nobody may read it, or be made public by
            // hand. The entries are listed, to set another visibility on first.
            var (entries, count) = await ctx.Content.GetEntriesNamingGroupAsync(step.Group!, Sample, takenDown: false, ct).ConfigureAwait(false);
            var result = step with { Affected = entries, AffectedCount = count };
            return count == 0 ? result : Refused(result, $"entries still name it in their visibility; give them another visibility first (entries.setVisibility), or rename the group with RenamedFrom");
        }
        if (step.Check == SchemaCheck.RemoveSite)
        {
            return await AnalyzeRemovalAsync(ctx, step, applied, code, ct).ConfigureAwait(false);
        }
        if (step.Check == SchemaCheck.MatchedList)
        {
            return step;
        }
        var typeKey = step.Type!;
        var stored = StoredKey(plan, typeKey);
        var type = code.FindType(typeKey);
        switch (step.Check)
        {
            case SchemaCheck.Values or SchemaCheck.Required when type?.FindField(step.Field!) is { } field:
            {
                if (step.Check == SchemaCheck.Values && field is { Constraints.Unique: true, Retired: false } && applied.FindType(stored) is { } was &&
                    type.EarlierField(field, was) is { } old && (!old.Constraints.Unique || old.Retired))
                {
                    // [Unique] added, or counting again as the field is made writable: published entries that share a value are listed too
                    // (their documents still have the field's applied key).
                    refused = [.. refused ?? [], .. await ctx.Content.GetDuplicateValuesAsync(stored, old.Key, ct).ConfigureAwait(false)];
                }
                return Affected(step, refused ?? []);
            }
            case SchemaCheck.Singleton when type is not null:
            {
                var candidates = await SingletonCandidatesAsync(ctx, code, applied, stored, type, ct).ConfigureAwait(false);
                var conflicting = candidates
                    .GroupBy(c => (c.Site, c.Key ?? ""))
                    .Where(g => g.Key.Site is null || g.Count() > 1 || (type.SingletonKey is not null && g.Key.Item2.Length == 0))
                    .SelectMany(g => g.Select(c => c.Entry))
                    .Order()
                    .ToList();
                if (candidates.Where(c => FieldValues.IsTooLongToIndex(c.Key)).Select(c => c.Entry).ToList() is { Count: > 0 } tooLong)
                {
                    return TooLong(step, [type.SingletonKey!], tooLong, [Shorten]);
                }
                return conflicting.Count == 0 ? Affected(step, []) : Refused(Affected(step, conflicting),
                    type.SingletonKey is { } key
                        ? $"entries share a site and '{key}' (or have no site or no '{key}'); delete the extra ones first"
                        : "a site has more than one entry of the type (or an entry has no site); delete the extra ones first");
            }
            case SchemaCheck.TreeRules when type is not null:
            {
                var violations = new List<Guid>();
                foreach (var (entry, childType, parent, parentType) in await ctx.Content.GetPlacementsAroundAsync(stored, ct).ConfigureAwait(false))
                {
                    var child = code.FindType(childType == stored ? typeKey : childType);
                    var parentSchema = parentType is null ? null : code.FindType(parentType == stored ? typeKey : parentType);
                    if (child is null || (parent is null ? !child.AllowsRoot : parentSchema is null || !parentSchema.AllowsChild(child)))
                    {
                        violations.Add(entry);
                    }
                }
                return Affected(step, violations);
            }
            case SchemaCheck.AllowedSites when type?.AllowedSites is { } sites:
                return Affected(step, await ctx.Content.GetEntriesOutsideSitesAsync(stored, sites, ct).ConfigureAwait(false));
            case SchemaCheck.RetireType:
            {
                var live = await ctx.Content.GetEntryIdsAsync(stored, EntryScope.Live, null, Sample, ct).ConfigureAwait(false);
                var count = live.Count == 0 ? 0 : (int)await ctx.Content.CountEntriesAsync(stored, EntryScope.Live, ct).ConfigureAwait(false);
                var result = step with { Affected = live, AffectedCount = count };
                return count == 0 ? result : Refused(result, "it has live entries; unpublish them, or delete them with a content migration, first");
            }
            case SchemaCheck.PruneData when step.Field is not null:
            {
                return await HoldsRemovedAsync(ctx, plan, step, applied, null, ct).ConfigureAwait(false) ? step : step with { Destructive = false, Description = step.Description + " (no stored values, so nothing is removed)" };
            }
            case SchemaCheck.PruneData:
            {
                var active = await ctx.Content.GetEntryIdsAsync(stored, EntryScope.Active, null, Sample, ct).ConfigureAwait(false);
                if (active.Count > 0)
                {
                    var count = (int)await ctx.Content.CountEntriesAsync(stored, EntryScope.Active, ct).ConfigureAwait(false);
                    return Refused(step with { Affected = active, AffectedCount = count }, "it still has entries; delete them first (a content migration can)");
                }
                var any = await ctx.Content.CountEntriesAsync(stored, EntryScope.All, ct).ConfigureAwait(false) > 0;
                return any ? step : step with { Destructive = false, Description = step.Description + " (it has no entries, so nothing is removed)" };
            }
            default:
                return step;
        }
    }

    /// <summary>
    /// The entries of a type whose languages differ in a matched list (items, order, types, shared references or
    /// invariant values), in published state, in the shared drafts or in any unfinished changeset's drafts.
    /// </summary>
    private static async ValueTask<SchemaStep> AnalyzeMatchedListsAsync(OperationContext ctx, SchemaPlan plan, SchemaStep step, ContentSchema code, CancellationToken ct)
    {
        var changesets = await UnfinishedChangesetsAsync(ctx, ct).ConfigureAwait(false);
        var mismatched = new Dictionary<Guid, List<string>>();
        foreach (var (typeKey, fieldKey) in step.MatchedLists.Distinct())
        {
            var stored = StoredKey(plan, typeKey);
            var type = code.FindType(typeKey);
            var field = type?.FindField(fieldKey);
            if (type is null || !type.HasVariants || field is null || !field.IsMatchedList(MatchedContext.Entry))
            {
                continue;
            }
            var running = ctx.Schema;
            ctx.Schema = code;
            try
            {
                for (Guid? after = null; ;)
                {
                    var ids = await ctx.Content.GetEntryIdsAsync(stored, EntryScope.All, after, Page, ct).ConfigureAwait(false);
                    if (ids.Count == 0)
                    {
                        break;
                    }
                    var inputs = await ctx.Content.GetEntryInputsAsync(ids, ct).ConfigureAwait(false);
                    foreach (var id in ids)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!inputs.TryGetValue(id, out var input))
                        {
                            continue;
                        }
                        var changes = changesets.Count == 0 ? [] : await ctx.Content.GetEntryChangesAsync(id, ct).ConfigureAwait(false);
                        var places = DifferingPlaces(ctx, code, input, typeKey, field, changesets, changes);
                        if (places.Count > 0)
                        {
                            mismatched[id] = mismatched.TryGetValue(id, out var before) ? [.. before.Union(places, StringComparer.Ordinal)] : places;
                        }
                    }
                    if (ids.Count < Page)
                    {
                        break;
                    }
                    after = ids[^1];
                }
            }
            finally
            {
                ctx.Schema = running;
            }
        }
        if (mismatched.Count == 0)
        {
            return step;
        }
        var known = step.Affected.ToHashSet();
        var added = mismatched.Keys.Where(id => !known.Contains(id)).Order().ToList();
        var entries = step.Affected.Concat(added).Order().ToList();
        var count = Math.Max(step.AffectedCount.GetValueOrDefault(), step.Affected.Count) + added.Count;
        var result = step with { Affected = [.. entries.Take(Sample)], AffectedCount = count };
        var more = count > Named ? $" and {count - Named} more" : "";
        var named = string.Join(", ", result.Affected.Take(Named).Select(id => mismatched.TryGetValue(id, out var places) ? $"{id} ({Places(places)})" : id.ToString()));
        return Refused(result,
            $"{count} {(count == 1 ? "entry has" : "entries have")} languages whose matched lists differ in their items, order or invariant values: {named}{more}; align them with entries.alignList first");
    }

    private static async ValueTask<List<ChangesetRow>> UnfinishedChangesetsAsync(OperationContext ctx, CancellationToken ct)
    {
        var all = new List<ChangesetRow>();
        (DateTimeOffset UpdatedAt, Guid Id)? after = null;
        while (true)
        {
            var page = await ctx.Content.ListChangesetsAsync(ChangesetStates.Unfinished, null, Page, ct, after).ConfigureAwait(false);
            all.AddRange(page);
            if (page.Count < Page)
            {
                return all;
            }
            after = (page[^1].UpdatedAt, page[^1].Id);
        }
    }

    /// <summary>Where one entry's languages differ, at most <see cref="Named"/> places of it.</summary>
    private static string Places(List<string> places) =>
        string.Join(", ", places.Take(Named)) + (places.Count > Named ? $" and {places.Count - Named} more" : "");

    /// <summary>
    /// The places where an entry's languages differ in the matched list: <c>published</c>, <c>shared drafts</c> and each
    /// unfinished changeset, or one for a deleted entry, which is aligned once it is restored. A changeset's languages it unpublishes or deletes are skipped, by the same rule
    /// as <see cref="MatchedWrites.AvailableLocales"/>. Reads with <paramref name="code"/> (its history included).
    /// </summary>
    private static List<string> DifferingPlaces(OperationContext ctx, ContentSchema code, EntryInputs input, string typeKey,
        FieldSchema field, IReadOnlyList<ChangesetRow> changesets, IReadOnlyList<ChangeRow> changes)
    {
        var places = new List<string>();
        var entry = input with { Entry = input.Entry with { Type = typeKey } };
        bool Differs(LoadedEntry loaded, ResolvedTarget target)
        {
            JsonArray? first = null;
            var hasFirst = false;
            foreach (var locale in MatchedWrites.AvailableLocales(loaded, target, changes))
            {
                if (loaded.Variant(locale) is not { Exists: true } part)
                {
                    continue;
                }
                var list = part.CurrentFields[field.Key] as JsonArray;
                if (!hasFirst)
                {
                    hasFirst = true;
                    first = list;
                }
                else if (!MatchedLists.Aligned(code, field, MatchedContext.Entry, first, list))
                {
                    return true;
                }
            }
            return false;
        }
        var deleted = input.Entry.Lifecycle == "deleted";
        if (input.Entry.CreatedIn is null)
        {
            // Published state alone: no drafts.
            if (Differs(EntryLoader.Load(ctx, entry with { Drafts = [] }, null), ResolvedTarget.Shared))
            {
                places.Add("published");
            }
            if (input.Drafts.Any(d => d.ChangesetId is null) && Differs(EntryLoader.Load(ctx, entry, null), ResolvedTarget.Shared))
            {
                places.Add(deleted ? "deleted, restore it to align it" : "shared drafts");
            }
        }
        foreach (var changeset in changesets)
        {
            if (input.Entry.CreatedIn is { } created && created != changeset.Id)
            {
                continue;
            }
            if (input.Entry.CreatedIn is null && !input.Drafts.Any(d => d.ChangesetId == changeset.Id))
            {
                continue;
            }
            if (Differs(EntryLoader.Load(ctx, entry, changeset.Id), new ResolvedTarget(changeset)))
            {
                places.Add($"changeset {changeset.Id}");
            }
        }
        return places;
    }

    /// <summary>The steps of a plan that remove a field's values (a type's, a component's, a plain object's or a removed component type's) and weren't judged to remove any.</summary>
    /// <param name="plan">The plan before its analysis, which leaves out some steps with nothing to do.</param>
    public static IReadOnlyList<SchemaStep> RemovingNothing(SchemaPlan plan, SchemaPlan analysed) =>
        [.. plan.Steps.Where(s => s is { Kind: SchemaStepKind.Prune, Field: not null, Check: SchemaCheck.PruneData or SchemaCheck.FormerType } && !analysed.Steps.Any(a =>
            a.Destructive && a.Kind == s.Kind && a.Type == s.Type && a.Object == s.Object && a.Field == s.Field && a.From == s.From && ReferenceEquals(a.StoredObjects, s.StoredObjects)))];

    /// <summary>Whether anything stored, or one entry (its type's applied key with it), holds a value that a step of <see cref="RemovingNothing"/>'s kind removes.</summary>
    public static async ValueTask<bool> HoldsRemovedAsync(OperationContext ctx, SchemaPlan plan, SchemaStep step, ContentSchema applied, (Guid Id, string Type)? entry, CancellationToken ct)
    {
        if (step.Check == SchemaCheck.FormerType)
        {
            return await HasFormerTypeAsync(ctx, step, applied, ct, entry).ConfigureAwait(false);
        }
        if (step.Object is not null)
        {
            return await HasInObjectsAsync(ctx, applied, step.StoredObjects, applied.Objects.First(o => o.Name == step.StoredObjects[0]).FindField(step.Field!)!.VersionKeys, ct, entry: entry).ConfigureAwait(false);
        }
        // Versions keep a value under the key the field had when they were written.
        var stored = StoredKey(plan, step.Type!);
        var owner = applied.FindType(stored)!;
        var keys = owner.FindField(step.Field!)!.VersionKeys.ToList();
        if (owner.IsComponent && await HasNestedAsync(ctx, applied, stored, null, keys, ct, entry: entry).ConfigureAwait(false))
        {
            return true;
        }
        foreach (var key in entry is null || entry.Value.Type == stored ? keys : [])
        {
            if (entry is { } one ? await ctx.Content.HasStoredValuesAsync(stored, $"$ ? (exists(@.\"{key}\"))", ct, one.Id).ConfigureAwait(false)
                : await ctx.Content.HasStoredFieldAsync(stored, key, ct).ConfigureAwait(false))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>The locales of a site being removed that no site of the code's model has.</summary>
    public static IReadOnlyList<string> OrphanLocales(ContentSchema? applied, ContentSchema code, string site) =>
        [.. (applied?.FindSite(site)?.Locales ?? []).Except(code.AllLocales, StringComparer.Ordinal)];

    /// <summary>
    /// A site being removed (docs/spec/04-schema.md#removing-a-site): refused while any entry of it is live, a scheduled
    /// changeset holds one, an entry outside it refers to one, or a shared entry has a variant in a locale only it has;
    /// otherwise everything applying the step removes or changes is listed. With nothing stored, it isn't destructive.
    /// </summary>
    private static async ValueTask<SchemaStep> AnalyzeRemovalAsync(OperationContext ctx, SchemaStep step, ContentSchema applied, ContentSchema code, CancellationToken ct)
    {
        var site = step.Site!;
        var orphans = OrphanLocales(applied, code, site);
        var footprint = await ctx.Content.GetSiteFootprintAsync(site, orphans, Sample, ctx.Now, ct).ConfigureAwait(false);
        var webhooks = (await ctx.Session.Platform.ListWebhooksAsync(ct).ConfigureAwait(false)).Where(w => w.Sites.Contains(site)).ToList();
        var unseen = await ChangesetAccess.UnseenAsync(ctx, [.. footprint.ScheduledChangesets.Concat(footprint.Changesets).Distinct()], ct).ConfigureAwait(false);
        var removal = new SiteRemoval
        {
            Entries = footprint.EntryCount,
            Drafts = footprint.Drafts,
            Versions = footprint.Versions,
            Routes = footprint.Routes,
            Redirects = footprint.Redirects,
            Changesets = [.. footprint.Changesets.Where(id => !unseen.Contains(id))],
            Tokens = footprint.Tokens,
            Grants = footprint.Grants,
            Webhooks = [.. webhooks.Where(w => w.Sites.Count > 1).Select(w => w.Name)],
            DisabledWebhooks = [.. webhooks.Where(w => w.Sites.Count == 1).Select(w => w.Name)],
            Locales = orphans,
        };
        var result = step with { Affected = footprint.Entries, AffectedCount = footprint.EntryCount, Removal = removal };
        var refusals = new List<string>();
        if (footprint.LiveCount > 0)
        {
            result = result with { Affected = footprint.Live, AffectedCount = footprint.LiveCount };
            refusals.Add($"{footprint.LiveCount} of its entries are live; unpublish them first (through a changeset and its review, as usual)");
        }
        if (footprint.ScheduledChangesets.Count > 0)
        {
            var seen = footprint.ScheduledChangesets.Where(id => !unseen.Contains(id)).ToList();
            var hidden = footprint.ScheduledChangesets.Count - seen.Count;
            var listed = seen.Count == 0 ? "" : string.Join(", ", seen);
            var scheduled = hidden == 0 ? listed : listed.Length == 0 ? $"{hidden} you don't read" : $"{listed}; {hidden} more you don't read";
            refusals.Add($"changesets scheduled to publish hold its entries ({scheduled}); unschedule them first");
        }
        if (footprint.ReferencedFromCount > 0)
        {
            if (refusals.Count == 0)
            {
                result = result with { Affected = footprint.ReferencedFrom, AffectedCount = footprint.ReferencedFromCount };
            }
            refusals.Add(ReferencedFrom(footprint.ReferencedFromCount));
        }
        if (footprint.SharedVariantCount > 0)
        {
            if (refusals.Count == 0)
            {
                result = result with { Affected = footprint.SharedVariants, AffectedCount = footprint.SharedVariantCount };
            }
            refusals.Add($"{footprint.SharedVariantCount} shared entries have variants in {string.Join(", ", orphans)}, which no other site has (removing a locale isn't supported yet)");
        }
        if (refusals.Count > 0)
        {
            return Refused(result, string.Join("; ", refusals));
        }
        var anything = footprint.EntryCount > 0 || footprint.Routes > 0 || footprint.Redirects > 0 || footprint.Tokens > 0 || footprint.Grants > 0 || webhooks.Count > 0;
        if (!anything)
        {
            return result with { Destructive = false, Description = step.Description + " (nothing is stored for it, so nothing is removed)" };
        }
        // The counts are for the person reading the plan, and change as people work (an autosave's checkpoint, a preview link):
        // the plan's hash and a confirm token cover what decides the removal instead (StableDescription), which the refusals
        // above keep true when it applies.
        var parts = new List<string>
        {
            $"{removal.Entries} entries", $"{removal.Drafts} drafts", $"{removal.Versions} versions", $"{removal.Routes} routes", $"{removal.Redirects} redirects",
        };
        if (footprint.Changesets.Count > 0)
        {
            parts.Add($"their drafts and changes in {footprint.Changesets.Count} changesets");
        }
        if (removal.Tokens > 0)
        {
            parts.Add($"{removal.Tokens} tokens revoked");
        }
        if (removal.Grants > 0)
        {
            parts.Add($"{removal.Grants} grants");
        }
        if (webhooks.Count > 0)
        {
            parts.Add($"{webhooks.Count} webhooks' site filter ({removal.DisabledWebhooks.Count} disabled)");
        }
        return result with
        {
            Description = $"Remove site '{site}': {string.Join(", ", parts)}",
            StableDescription = orphans.Count == 0 ? step.Description : $"{step.Description}; the locales {string.Join(", ", orphans)} go with it",
        };
    }

    public static string ReferencedFrom(int count) => $"{count} entries outside it refer to its entries; point them elsewhere first";

    /// <summary>
    /// Whether anything stored reads as the former enum member a step is about until now, and so may be in the documents as it: in the field, wherever its type or object is, under any key
    /// that does (<see cref="SchemaHistory.KeysReadAs"/>), or in the documents for a computed value, which only they hold.
    /// </summary>
    private static async ValueTask<bool> HasFormerMemberAsync(OperationContext ctx, SchemaPlan plan, SchemaStep step, ContentSchema applied, ContentSchema code, CancellationToken ct)
    {
        if (step.Object is not null)
        {
            var obj = code.Objects.First(o => o.Name == step.Object);
            foreach (var name in step.StoredObjects)
            {
                var earlier = applied.Objects.First(o => o.Name == name);
                var old = obj.EarlierField(obj.FindField(step.Field!)!, earlier)!;
                foreach (var member in applied.History.KeysReadAs(earlier, old.Key, step.StoredMember!))
                {
                    if (await HasInObjectsAsync(ctx, applied, [name], old.VersionKeys, ct, member).ConfigureAwait(false))
                    {
                        return true;
                    }
                }
            }
            return false;
        }
        var (type, was) = (code.FindType(step.Type!)!, applied.FindType(StoredKey(plan, step.Type!))!);
        if (type.FindField(step.Field!) is not { } field)
        {
            return await ctx.Content.HasProjectedValuesAsync(was.Key, $"$.\"fields\" ? (@.\"{step.Field}\" == \"{step.StoredMember}\")", ct).ConfigureAwait(false);
        }
        var earlierField = type.EarlierField(field, was)!;
        var keys = earlierField.VersionKeys.ToList();
        foreach (var member in applied.History.KeysReadAs(was, earlierField.Key, step.StoredMember!))
        {
            foreach (var key in was.CanBeEntry ? keys : [])
            {
                if (await ctx.Content.HasStoredValuesAsync(was.Key, $"$ ? (@.\"{key}\" == \"{member}\")", ct).ConfigureAwait(false))
                {
                    return true;
                }
            }
            if (was.IsComponent && await HasNestedAsync(ctx, applied, was.Key, null, keys, ct, member).ConfigureAwait(false))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Whether any version or draft has a component of a step's former type, under any key that reads as it, and with a value under the step's field when it has one.</summary>
    private static async ValueTask<bool> HasFormerTypeAsync(OperationContext ctx, SchemaStep step, ContentSchema applied, CancellationToken ct, (Guid Id, string Type)? entry = null)
    {
        var named = string.Join(" || ", applied.History.TypeKeysReadAs(step.From!).SelectMany(k => new[] { $"@.\"type\" == \"{k}\"", $"@.\"componentType\" == \"{k}\"" }));
        var paths = step.Field is null ? [""] : applied.History.FormerFieldKeys(step.From!, step.Field).Select(k => $" ? (exists(@.\"{k}\"))").ToArray();
        foreach (var type in applied.Types.Where(t => t.CanBeEntry && (entry is null || entry.Value.Type == t.Key)))
        {
            foreach (var path in paths)
            {
                if (await ctx.Content.HasStoredValuesAsync(type.Key, $"$.** ? ({named}).\"fields\"{path}", ct, entry?.Id).ConfigureAwait(false))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static async ValueTask<bool> HasInObjectsAsync(OperationContext ctx, ContentSchema applied, IReadOnlyList<string> objects, IEnumerable<string> keys, CancellationToken ct, string? member = null,
        (Guid Id, string Type)? entry = null)
    {
        foreach (var obj in objects)
        {
            if (await HasNestedAsync(ctx, applied, null, obj, keys, ct, member, entry).ConfigureAwait(false))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Whether any stored instance of a component type or a plain object type (in any version or draft) has a value under one of the keys, or the enum <paramref name="member"/> (also as an item of a list).</summary>
    private static async ValueTask<bool> HasNestedAsync(OperationContext ctx, ContentSchema applied, string? component, string? obj, IEnumerable<string> keys, CancellationToken ct, string? member = null,
        (Guid Id, string Type)? entry = null)
    {
        foreach (var (type, path) in SchemaPlanner.InstancePaths(applied, component, obj).Where(p => entry is null || entry.Value.Type == p.Type))
        {
            foreach (var key in keys)
            {
                if (await ctx.Content.HasStoredValuesAsync(type, $"{path} ? ({(member is null ? $"exists(@.\"{key}\")" : $"@.\"{key}\" == \"{member}\"")})", ct, entry?.Id).ConfigureAwait(false))
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Field indexes that should exist but don't (dropped by hand, or a failed build), and leftover ones no indexed field
    /// has: steps that create or drop them, beside what the plan already does.
    /// </summary>
    public static async ValueTask<SchemaPlan> RepairIndexesAsync(OperationContext ctx, SchemaPlan plan, ContentSchema code, CancellationToken ct)
    {
        var existing = (await ctx.Session.Schema.GetFieldIndexesAsync(ct).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
        var actions = plan.Steps.SelectMany(s => s.Actions).ToList();
        var created = actions.Where(a => a.Kind == SchemaActionKind.CreateIndex).Select(a => a.Index!).ToHashSet(StringComparer.Ordinal);
        var dropped = actions.Where(a => a.Kind == SchemaActionKind.DropIndex).Select(a => a.Index!).ToHashSet(StringComparer.Ordinal);
        var expected = new Dictionary<string, (ContentTypeSchema Type, FieldSchema Field, bool SortKey)>(StringComparer.Ordinal);
        foreach (var type in code.Types)
        {
            foreach (var field in type.Fields)
            {
                if (field.Manifest.Filterable || (field.Manifest.Sortable && !field.SortsByKey))
                {
                    expected[SchemaPlanner.IndexName(type.Key, field.Key)] = (type, field, false);
                }
                if (field.SortsByKey)
                {
                    expected[SchemaPlanner.SortKeyIndexName(type.Key, field.Key)] = (type, field, true);
                }
            }
        }
        var steps = new List<SchemaStep>(plan.Steps);
        foreach (var (name, (type, field, sortKey)) in expected.Where(e => !existing.Contains(e.Key) && !created.Contains(e.Key)))
        {
            steps.Add(new SchemaStep
            {
                Kind = SchemaStepKind.Index, Type = type.Key, Field = field.Key, ConsumerSafe = true, ExpandCompatible = true,
                Description = $"Create the missing index of '{type.Key}.{field.Key}' ({name})",
                Actions = [new SchemaAction
                {
                    Kind = SchemaActionKind.CreateIndex, Type = type.Key, Field = field.Key, Index = name,
                    Method = sortKey ? "btree" : SchemaPlanner.IndexMethod(field), SortKeyIndex = sortKey,
                }],
            });
        }
        foreach (var name in existing.Where(n => !expected.ContainsKey(n) && !dropped.Contains(n)).Order(StringComparer.Ordinal))
        {
            steps.Add(new SchemaStep
            {
                Kind = SchemaStepKind.Index, ConsumerSafe = true, ExpandCompatible = true,
                Description = $"Drop the leftover index {name} (no indexed field has it)",
                Actions = [new SchemaAction { Kind = SchemaActionKind.DropIndex, Index = name }],
            });
        }
        return steps.Count == plan.Steps.Count ? plan : plan with { Steps = steps };
    }

    /// <summary>
    /// For each step that checks published values, the entries with a value the field's rules (constraints, enum members, or being
    /// required) refuse, wherever the field is stored: a type's own, and a component's or plain object's in every field of every type
    /// that can hold it, at any depth, but not inside a retired field, whose values publishing doesn't check. A field made writable again
    /// has the values refused inside it too, missing ones included. A step that makes references required (a field that becomes required, or
    /// one made writable again around fields that are) has the entries whose references point to what won't be live where they are served, or
    /// that fewer readers may read than the referrer, by the rules publishing refuses them by (<see cref="Publishing.CheckRequiredReferencesAsync"/>,
    /// <see cref="Publishing.CheckReferenceVisibilityAsync"/>) with the visibilities the plan leaves. Each type is read once, whatever number of steps look at it, and only
    /// the fields they look at.
    /// </summary>
    private static async ValueTask<Dictionary<SchemaStep, HashSet<Guid>>> RefusedValuesAsync(OperationContext ctx, SchemaPlan plan, ContentSchema applied, ContentSchema code, CancellationToken ct)
    {
        var refused = new Dictionary<SchemaStep, HashSet<Guid>>(ReferenceEqualityComparer.Instance);
        // The entries still have the keys of before the plan, which may rename their types.
        var renamed = plan.Steps.Where(s => s is { Kind: SchemaStepKind.Rename, Type: not null, Field: null, From: not null, Check: not SchemaCheck.FormerType }).ToDictionary(s => s.From!, s => s.Type!, StringComparer.Ordinal);
        var targetTypes = new Dictionary<Guid, string?>();
        // Values whose stored types don't say whether their references are allowed: checked once their targets are read, a page at a time.
        var doubtful = new List<(Guid Entry, FieldSite Site)>();
        // The references the plan's steps make required, with the locale of the variant that holds them (null: wherever the entry is
        // live): checked once it is read where they and their entries are published, a page at a time too.
        var required = new List<(Guid Entry, string? Locale, Guid Target, IReadOnlyList<SchemaStep> Steps)>();
        var checks = plan.Steps.Where(s => s.Check is SchemaCheck.Values or SchemaCheck.Required && Checked(s) is not null).ToLookup(s => Checked(s)!);
        var inside = checks.Where(c => c.Any(s => s.ChecksInside)).Select(c => c.Key).ToHashSet();
        foreach (var type in code.Types.Where(t => t.CanBeEntry && checks.Count > 0))
        {
            var holders = type.Fields.Where(f => checks.Contains(f) || SchemaPlanner.Embedded(code, new SingleField(f)).Any(set => set.Fields.Any(checks.Contains))).ToList();
            if (holders.Count == 0)
            {
                continue;
            }
            await foreach (var page in PublishedValuesAsync(ctx, plan, code, type, holders, ct).ConfigureAwait(false))
            {
                foreach (var (entry, holder, value, locale) in page)
                {
                    CheckValue(entry, holder, value, locale);
                }
                await CheckDoubtfulAsync().ConfigureAwait(false);
                await CheckRequiredAsync().ConfigureAwait(false);
            }
        }
        return refused;

        FieldSchema? Checked(SchemaStep step) =>
            (step.Object is { } name ? (IFieldSet?)code.Objects.FirstOrDefault(o => o.Name == name) : code.FindType(step.Type!))?.FindField(step.Field!);

        void CheckValue(Guid entry, FieldSchema holder, JsonNode? value, string? locale)
        {
            var values = new JsonObject { [holder.Key] = holder.UpgradeValue(value?.DeepClone()) };
            foreach (var site in ValueWalker.Fields(code, new SingleField(holder), values).Where(s => !s.Retired && (checks.Contains(s.Field) || WritableAround(s).Any())))
            {
                FindRequired(entry, site, locale);
                if (FieldValues.DoubtfulTargets(site).Any(t => !targetTypes.ContainsKey(t)))
                {
                    doubtful.Add((entry, site));
                    continue;
                }
                CheckSite(entry, site);
            }
        }

        async ValueTask CheckDoubtfulAsync()
        {
            if (doubtful.Count == 0)
            {
                return;
            }
            var wanted = doubtful.SelectMany(d => FieldValues.DoubtfulTargets(d.Site)).Where(t => !targetTypes.ContainsKey(t)).Distinct().ToList();
            var heads = await ctx.Content.GetEntryHeadsAsync(wanted, ct).ConfigureAwait(false);
            foreach (var id in wanted)
            {
                targetTypes[id] = heads.TryGetValue(id, out var head) ? renamed.GetValueOrDefault(head.Type, head.Type) : null;
            }
            foreach (var (entry, site) in doubtful)
            {
                CheckSite(entry, site);
            }
            doubtful.Clear();
        }

        void CheckSite(Guid entry, FieldSite site)
        {
            var (missing, wrong) = Refuses(site);
            // A missing value of the step's own field is its require step's; one deeper inside has no other step in this plan.
            var steps = checks[site.Field].Where(s => s.Check == SchemaCheck.Required ? missing : wrong)
                .Concat(missing || wrong ? WritableAround(site).Distinct().SelectMany(f => checks[f]).Where(s => s.ChecksInside) : []);
            foreach (var step in steps)
            {
                Refuse(step, entry);
            }
        }

        void Refuse(SchemaStep step, Guid entry) => (refused.TryGetValue(step, out var entries) ? entries : refused[step] = []).Add(entry);

        void FindRequired(Guid entry, FieldSite site, string? locale)
        {
            if (site.Field.Kind is not (FieldKind.Ref or FieldKind.Refs or FieldKind.Asset or FieldKind.Link or FieldKind.Component or FieldKind.Components or FieldKind.RichText))
            {
                return;
            }
            // As for a missing value: the step's own field is its require step's, when it is required.
            List<SchemaStep> steps = [.. checks[site.Field].Where(s => s.Check == SchemaCheck.Required || (s.ChecksInside && !site.Required)),
                .. WritableAround(site).Distinct().SelectMany(f => checks[f]).Where(s => s.ChecksInside)];
            if (steps.Count == 0)
            {
                return;
            }
            try
            {
                // An entry is live wherever it refers to itself.
                required.AddRange(ValueWalker.References(site).Where(r => r.Required && r.Target != entry).Select(r => r.Target).Distinct().ToList()
                    .Select(target => (entry, locale, target, (IReadOnlyList<SchemaStep>)steps)));
            }
            catch (InvalidOperationException)
            {
                // A value of another kind (see Refuses), which refers to nothing.
            }
        }

        async ValueTask CheckRequiredAsync()
        {
            if (required.Count == 0)
            {
                return;
            }
            var live = await LiveAsync([.. required.SelectMany(r => new[] { r.Entry, r.Target }).Distinct()]).ConfigureAwait(false);
            var liveReferences = new List<(Guid Entry, Guid Target, IReadOnlyList<SchemaStep> Steps)>();
            foreach (var (entry, locale, target, steps) in required)
            {
                var entryDocs = (live.GetValueOrDefault(entry) ?? []).Where(d => locale is null || d.Locale == locale).ToList();
                if (entryDocs.Count == 0)
                {
                    continue;
                }
                var there = live.GetValueOrDefault(target);
                if (entryDocs.Any(d => !Publishing.IsLiveIn(there, d.SiteId, EntryLoader.FallbackChain(code, d.SiteId, d.Locale))))
                {
                    foreach (var step in steps)
                    {
                        Refuse(step, entry);
                    }
                }
                liveReferences.Add((entry, target, steps));
            }
            if (liveReferences.Count > 0)
            {
                // Judged as the plan will leave visibilities: its group renames and type minima are the code's.
                var effective = await Visibilities.PlanEffectiveAsync(ctx, plan, code, renamed,
                    [.. liveReferences.SelectMany(r => new[] { r.Entry, r.Target }).Distinct()], ct).ConfigureAwait(false);
                foreach (var (entry, target, steps) in liveReferences)
                {
                    if (!(effective.GetValueOrDefault(entry) ?? VisibilityRule.Public).Implies(effective.GetValueOrDefault(target) ?? VisibilityRule.Public))
                    {
                        foreach (var step in steps)
                        {
                            Refuse(step, entry);
                        }
                    }
                }
            }
            required.Clear();
        }

        // Where entries will have documents once the plan is applied (Publishing.LiveKeys): it may add locales, or give a type its first variants.
        async ValueTask<Dictionary<Guid, IReadOnlyList<DocumentKey>>> LiveAsync(IReadOnlyCollection<Guid> ids)
        {
            var live = new Dictionary<Guid, IReadOnlyList<DocumentKey>>();
            foreach (var parts in (await ctx.Content.GetPublishedPartsAsync(ids, ct).ConfigureAwait(false)).GroupBy(p => (p.Entry, p.Type, p.Site)))
            {
                var (id, stored, site) = parts.Key;
                if (parts.Any(p => p.Locale == PartRow.Invariant))
                {
                    var variants = code.FindType(renamed.GetValueOrDefault(stored, stored)) is { HasVariants: true } && applied.FindType(stored) is { HasVariants: true };
                    live[id] = [.. EntryLoader.EntryLocales(code, site).Where(l => !variants || parts.Any(p => p.Locale == l)).Select(l => new DocumentKey(site, l))];
                }
            }
            return live;
        }

        // The fields around one that the plan makes writable again (more than once when it is inside itself, as a menu's items).
        IEnumerable<FieldSchema> WritableAround(FieldSite site)
        {
            for (var around = inside.Count == 0 ? null : site.Around; around is not null; around = around.Around)
            {
                if (inside.Contains(around.Field))
                {
                    yield return around.Field;
                }
            }
        }

        (bool Missing, bool Wrong) Refuses(FieldSite site)
        {
            try
            {
                var issues = FieldValues.CheckField(site, targetTypes.GetValueOrDefault, ctx.Patterns);
                return (issues.Any(i => i.Code == "requiredMissing"), issues.Any(i => i.Code != "requiredMissing"));
            }
            catch (Exception ex) when (ex is InvalidOperationException or FormatException)
            {
                // A value of another kind: earlier versions applied a kind change inside a plain object (#288).
                return (false, true);
            }
        }
    }

    /// <summary>
    /// What some fields of a type hold in its published entries, as they are read once the plan is applied: the fields' default where nothing is
    /// stored, and the locale of the variant that holds a value (null: wherever the entry is live). A page of entries at a time.
    /// </summary>
    private static async IAsyncEnumerable<List<(Guid Entry, FieldSchema Field, JsonNode? Value, string? Locale)>> PublishedValuesAsync(OperationContext ctx, SchemaPlan plan,
        ContentSchema code, ContentTypeSchema type, IReadOnlyList<FieldSchema> fields, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        // A field may be renamed in the same plan, or since a version was published: its values are under any of its keys.
        var keys = fields.SelectMany(f => f.VersionKeys).ToHashSet(StringComparer.Ordinal);
        var variants = fields.Any(f => f.Localized);
        Guid? after = null;
        while (await ctx.Content.GetPublishedValuesAsync(StoredKey(plan, type.Key), keys, variants, after, Page, ct).ConfigureAwait(false) is { Count: > 0 } page)
        {
            var found = new List<(Guid Entry, FieldSchema Field, JsonNode? Value, string? Locale)>();
            foreach (var entry in page.GroupBy(p => p.Entry))
            {
                Read(found, entry.Key, [.. entry.Where(p => p.SchemaHash is not null)
                    .Select(p => (p.Locale!, code.History.Rekey(type, p.ValuesJson is { } json ? StoredJson.Parse(json)!.AsObject() : [], p.SchemaHash!)))]);
            }
            yield return found;
            after = page[^1].Entry;
        }

        void Read(List<(Guid Entry, FieldSchema Field, JsonNode? Value, string? Locale)> found, Guid entry, List<(string Locale, JsonObject Values)> parts)
        {
            var invariant = parts.FirstOrDefault(p => p.Locale == PartRow.Invariant).Values;
            var localized = parts.Where(p => p.Locale != PartRow.Invariant).ToList();
            foreach (var field in fields)
            {
                if (!field.Localized)
                {
                    if (invariant is not null)
                    {
                        found.Add((entry, field, field.TryRead(invariant, out var value) ? value : field.CreateDefault(), null));
                    }
                    continue;
                }
                // As the entry loader reads it: a value from before the field was localized is in the invariant part, until a variant sets its own.
                JsonNode? before = null;
                var fallsBack = invariant is not null && field.TryRead(invariant, out before);
                foreach (var (locale, values) in localized)
                {
                    found.Add((entry, field, field.TryRead(values, out var value) ? value : fallsBack ? before : field.CreateDefault(), locale));
                }
                if (localized.Count == 0 && fallsBack)
                {
                    // The type's first localized field: its variants are made when the plan applies.
                    found.Add((entry, field, before, null));
                }
            }
        }
    }

    /// <summary>
    /// Active entries of a singleton type with their site and the key their key field reads as, from the shared draft or,
    /// without one, the published version: under every key its stored values can have, and rekeyed through the history.
    /// </summary>
    internal static async ValueTask<IReadOnlyList<(Guid Entry, string? Site, string? Key)>> SingletonCandidatesAsync(OperationContext ctx, ContentSchema code, ContentSchema? applied,
        string storedType, ContentTypeSchema type, CancellationToken ct)
    {
        var field = type.SingletonKey is { } key ? type.FindField(key) : null;
        var rows = await ctx.Content.GetSingletonCandidatesAsync(storedType, field is null ? [] : [.. field.VersionKeys], ct).ConfigureAwait(false);
        if (field is null)
        {
            return [.. rows.Select(r => (r.Entry, r.Site, (string?)""))];
        }
        var revision = code.History.RevisionOf(applied?.Hash ?? "");
        return [.. rows.Select(r =>
        {
            var values = r.ValuesJson is null ? new JsonObject() : StoredJson.Parse(r.ValuesJson)!.AsObject();
            values = r.SchemaHash is { } hash ? code.History.Rekey(type, values, hash) : code.History.Rekey(type, values, revision);
            return (r.Entry, r.Site, field.TryRead(values, out var value) && value is not null ? value.ToString().Trim() : null);
        })];
    }

    private static SchemaStep Affected(SchemaStep step, IEnumerable<Guid> entries)
    {
        var distinct = entries.Distinct().Order().ToList();
        return step with { Affected = [.. distinct.Take(Sample)], AffectedCount = distinct.Count };
    }

    private static SchemaStep Refused(SchemaStep step, string why) =>
        step with { Supported = false, Description = $"{step.Description}: refused, {why}" };

    /// <summary>One field as a field set, to check its value alone.</summary>
    private sealed class SingleField(FieldSchema field) : IFieldSet
    {
        public IReadOnlyList<FieldSchema> Fields { get; } = [field];

        public FieldSchema? FindField(string key) => key == field.Key ? field : null;
    }
}

/// <summary>
/// Applies a plan's data actions (docs/spec/04-schema.md#applying-plans) in the schema apply's transaction, under the
/// publish lock, with every entry they touch locked up front. Actions over entries go through them in batches
/// (<see cref="BatchSize"/>), so a resumable run (M3, ADR 0020) can move each batch into a transaction of its own.
/// </summary>
internal static class SchemaApplication
{
    /// <summary>What a plan was judged by, which its steps compare with what they find when they write (<see cref="JudgeAgain"/>).</summary>
    /// <param name="Entries">
    /// The entries that were locked when the plan was judged (<see cref="LockAsync(OperationContext, SchemaPlan, CancellationToken)"/>). Nobody is kept from making
    /// others until the plan commits.
    /// </param>
    /// <param name="RemovingNothing">The steps that remove a field's values but were judged to find none (<see cref="SchemaAnalysis.RemovingNothing"/>).</param>
    internal sealed record Judgement(IReadOnlySet<Guid> Entries, IReadOnlyList<SchemaStep> RemovingNothing);

    public const int BatchSize = 500;

    /// <summary>Applies the plan's actions; returns the cache tags of what changed without an entry's own event (anchors, re-projected documents).</summary>
    /// <param name="applied">The model as applied before the plan: what a site's reroute moves is read from it.</param>
    /// <param name="tokens">The token cache, which forgets the tokens a removed site's revoke revoked once the apply commits.</param>
    /// <param name="judged">What the plan was judged by: a step that finds it would remove something that wasn't there then has it judged again.</param>
    public static async ValueTask<IReadOnlyList<string>> ApplyAsync(OperationContext ctx, SchemaPlan plan, CancellationToken ct, ContentSchema? applied = null,
        Tokens.TokenAuthenticator? tokens = null, Judgement? judged = null)
    {
        var actions = InOrder(plan);
        var tags = new List<string>();
        if (actions.Count == 0)
        {
            return tags;
        }
        // Applying a plan is a platform permission, so it writes entries of every site, whichever of them the actor reads. Its result names
        // none of their values, and what refuses it about one says nothing of it to such an actor (Problem.EntrySite).
        using var everySite = ctx.ReadEverySite();
        if (await LockAsync(ctx, actions, ct).ConfigureAwait(false) is { } locks)
        {
            ctx.EntriesLocked = true;
            // Schema actions rewrite shared publishing state of the entries they lock (types, visibilities, drafts,
            // routes, anchors): approved changesets holding them or their tree descendants can go stale.
            ctx.RecordSharedStateChange(locks);
            judged ??= new Judgement(locks, []);
        }
        judged ??= new Judgement(new HashSet<Guid>(), []);
        // What the plan says it removes, which is allowed by now: a field's values go from an entry made meanwhile too.
        var removes = plan.Steps.Where(s => s.Destructive).SelectMany(s => s.Actions).ToHashSet();
        if (actions.Any(a => a.Kind is SchemaActionKind.RenameGroup or SchemaActionKind.RemoveSite))
        {
            // These actions write api_tokens (group renames and a removed site's token revoke): the token lock serializes
            // with token creation and every revocation before their statements run (ADR 0022).
            await ctx.Session.Operations.LockTokensAsync(ct).ConfigureAwait(false);
        }
        try
        {
            var narrowed = new SortedSet<Guid>();
            foreach (var action in actions.Where(a => !Reroutes(a)))
            {
                if (action.Kind == SchemaActionKind.RemoveSite)
                {
                    await RemoveSiteAsync(ctx, action.Site!, applied, tokens, tags, judged, removes.Contains(action), ct).ConfigureAwait(false);
                    continue;
                }
                await RunAsync(ctx, plan, action, tags, narrowed, applied, judged, removes.Contains(action), ct).ConfigureAwait(false);
            }
            var reroutes = actions.Where(Reroutes).ToList();
            await RerouteAsync(ctx, reroutes, applied, tags, ct).ConfigureAwait(false);
            if (reroutes.Any(a => a.Kind == SchemaActionKind.RerouteType))
            {
                // A pattern can name a mount anew (its settings' field renamed) without a live page below it to bring the mount along.
                var behind = new List<RouteRow>();
                await Routing.SyncAnchorsAsync(ctx, [.. ctx.Schema.Sites.Select(s => s.Id)], [], [], behind, ct).ConfigureAwait(false);
                await Routing.KeepEarlierPathsAsync(ctx, behind, ct).ConfigureAwait(false);
                // And one it names anew leaves nothing under the earlier key, published or in a layer (#191).
                await Routing.PruneMountsAsync(ctx, ct).ConfigureAwait(false);
            }
            // A drafted page's route reads other entries' documents and routes (a mount's settings and page, a category's
            // slug), so drafts are projected once everything published is in place, and pages after what they hang off.
            var projected = actions.Where(a => a.Kind is SchemaActionKind.RebuildDocuments or SchemaActionKind.CreateVariants or SchemaActionKind.RerouteType)
                .Select(a => a.Type!).ToHashSet(StringComparer.Ordinal);
            // A site's URLs are in the routes of every draft there, whatever its type: the drafts of the types that aren't projected whole.
            var routed = reroutes.Any(a => a.Kind == SchemaActionKind.RerouteSite) ? RoutedTypes(ctx.Schema).Where(t => !projected.Contains(t)).ToHashSet(StringComparer.Ordinal) : [];
            foreach (var types in projected.Concat(routed)
                .GroupBy(t => ctx.Schema.FindType(t) switch { { IsTreePage: true } => 1, { IsPage: true } => 2, _ => 0 }).OrderBy(g => g.Key))
            {
                if (types.Key == 2 && reroutes.Count > 0)
                {
                    // The layers' own mounts, which the pages below them read. A layer may move one in drafts the plan doesn't touch.
                    await DraftProjection.SyncLayerMountsAsync(ctx, ct).ConfigureAwait(false);
                }
                foreach (var type in types)
                {
                    if (routed.Contains(type))
                    {
                        foreach (var batch in (await ctx.Content.GetDraftedEntriesAsync(null, [type], ct).ConfigureAwait(false)).Chunk(BatchSize))
                        {
                            await DraftProjection.RefreshAsync(ctx, batch, ct).ConfigureAwait(false);
                        }
                        continue;
                    }
                    await ForEachBatchAsync(ctx, type, EntryScope.Active, (IReadOnlyList<Guid> batch) => DraftProjection.RefreshAsync(ctx, batch, ct), ct).ConfigureAwait(false);
                }
            }
            // A draft document's visibility follows its type's minimum and its parent's effective visibility, whatever its own type.
            narrowed.UnionWith(await ctx.Content.GetDraftedChildrenAsync(narrowed, ct).ConfigureAwait(false));
            foreach (var batch in narrowed.Chunk(BatchSize))
            {
                await DraftProjection.RefreshAsync(ctx, batch, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            ctx.EntriesLocked = false;
        }
        return tags.Count == 0 ? [] : Publishing.WithBudgetTag(ctx.Schema, tags, allSites: true);
    }

    /// <summary>
    /// Takes the publish lock and locks every entry the plan's actions touch, as <see cref="ApplyAsync"/> does. A caller that
    /// decides by what is stored whether the plan may apply takes them first, so no draft is written between the two.
    /// </summary>
    /// <returns>The entries locked: those the plan can be judged by.</returns>
    public static async ValueTask<IReadOnlySet<Guid>> LockAsync(OperationContext ctx, SchemaPlan plan, CancellationToken ct)
    {
        var actions = InOrder(plan);
        var matchedTypes = plan.Steps
            .SelectMany(s => s.MatchedLists.Select(m => m.Type))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (actions.All(a => a.Kind is SchemaActionKind.CreateIndex or SchemaActionKind.DropIndex) && matchedTypes.Count == 0)
        {
            return new HashSet<Guid>();
        }
        await ctx.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
        var ids = new SortedSet<Guid>();
        if (actions.Any(a => a.Kind is not (SchemaActionKind.CreateIndex or SchemaActionKind.DropIndex)))
        {
            ids.UnionWith(await EntriesToLockAsync(ctx, actions, ct).ConfigureAwait(false));
        }
        foreach (var type in matchedTypes)
        {
            ids.UnionWith(await AllAsync(ctx, SchemaAnalysis.StoredKey(plan, type), EntryScope.All, ct).ConfigureAwait(false));
        }
        await ctx.Content.LockEntriesAsync([.. ids], ct).ConfigureAwait(false);
        return ids;
    }

    /// <summary>
    /// Rolls the plan back and has it judged again from the start: a step would remove something that wasn't there when it was judged. Then that counts too, so a
    /// step that began as removing nothing needs <c>allowDestructive</c>. Only for what the judging would find: anything else would be met again each time, and a
    /// step that only reshapes what is stored has nothing to be judged by, so it takes new entries along.
    /// </summary>
    /// <param name="what">What the plan would have removed.</param>
    private static ProblemException JudgeAgain(string what) =>
        new(Fail.Conflict(ConflictReason.ConcurrentChange, $"The schema plan would remove {what}, made while the plan was being applied.",
            "Nothing was changed. Apply the plan again: it is judged by what is stored then.").Problem) { RunAgain = true };

    private static void JudgeAgain(IEnumerable<Guid> removedFrom, Judgement judged, Func<Guid, string> what)
    {
        foreach (var id in removedFrom.Where(id => !judged.Entries.Contains(id)))
        {
            throw JudgeAgain(what(id));
        }
    }

    /// <summary>The entries locked, or null when the actions touch no content.</summary>
    private static async ValueTask<SortedSet<Guid>?> LockAsync(OperationContext ctx, List<SchemaAction> actions, CancellationToken ct)
    {
        if (actions.All(a => a.Kind is SchemaActionKind.CreateIndex or SchemaActionKind.DropIndex))
        {
            return null;
        }
        await ctx.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
        var locks = await EntriesToLockAsync(ctx, actions, ct).ConfigureAwait(false);
        await ctx.Content.LockEntriesAsync([.. locks], ct).ConfigureAwait(false);
        return locks;
    }

    /// <summary>
    /// The plan's actions in the order they run, which isn't the steps': a step names types other steps change (a
    /// component's rename, the types that embed it), and the steps follow the manifest's types. Type renames go first, so
    /// every other action finds its entries under the key it names. Then what changes stored values and keys, and after it
    /// the documents, projected again once per type from all of that. Routes go last: they are computed from the rewritten
    /// values and from other entries' documents (a mount's settings, a category's slug), all of them in one publish
    /// (<see cref="RerouteAsync"/>). <see cref="ApplyAsync"/> projects drafts after them all.
    /// </summary>
    internal static List<SchemaAction> InOrder(SchemaPlan plan) =>
        [.. plan.Steps.SelectMany(s => s.Actions)
            .SelectMany(a => a.Kind == SchemaActionKind.PruneField ? [a, new SchemaAction { Kind = SchemaActionKind.RebuildDocuments, Type = a.Type }] : new[] { a })
            .Distinct()
            .OrderBy(a => a.Kind switch
            {
                SchemaActionKind.RenameTypeKey => 0,
                // Fill a type's keys before an index is made over them, so the rows aren't updated one at a time.
                SchemaActionKind.RefreshSortKeys => 1,
                SchemaActionKind.RebuildDocuments => 3,
                SchemaActionKind.RerouteType or SchemaActionKind.RerouteSite => 4,
                _ => 2,
            })];

    private static bool Reroutes(SchemaAction action) => action.Kind is SchemaActionKind.RerouteType or SchemaActionKind.RerouteSite;

    /// <summary>The types whose drafts write draft routes: pages, and the types a route pattern takes a prefix from (a category).</summary>
    private static List<string> RoutedTypes(ContentSchema schema) =>
        [.. schema.Types.Where(t => t.IsPage || DraftProjection.IsReferencePrefixSource(schema, t)).Select(t => t.Key)];

    private static async ValueTask<SortedSet<Guid>> EntriesToLockAsync(OperationContext ctx, IReadOnlyList<SchemaAction> actions, CancellationToken ct)
    {
        var ids = new SortedSet<Guid>();
        var renamed = actions.Where(a => a.Kind == SchemaActionKind.RenameTypeKey).ToDictionary(a => a.Type!, a => a.From!, StringComparer.Ordinal);
        foreach (var action in actions)
        {
            switch (action.Kind)
            {
                case SchemaActionKind.RenameTypeKey:
                    ids.UnionWith(await AllAsync(ctx, action.From!, EntryScope.All, ct).ConfigureAwait(false));
                    break;
                case SchemaActionKind.RerouteType or SchemaActionKind.RerouteSite:
                    // Routes hang off each other (parents, mounts, anchors), so every live page may move.
                    foreach (var page in ctx.Schema.Types.Where(t => t.IsPage))
                    {
                        ids.UnionWith(await AllAsync(ctx, renamed.GetValueOrDefault(page.Key, page.Key), EntryScope.Live, ct).ConfigureAwait(false));
                    }
                    var anchored = ctx.Schema.Types.Where(t => t.Route?.AnchorKey is not null).Select(t => t.Key).ToList();
                    if (anchored.Count > 0)
                    {
                        ids.UnionWith(await ctx.Content.GetDraftedEntriesAsync(null, anchored, ct).ConfigureAwait(false));
                    }
                    if (action.Type is { } rerouted)
                    {
                        // Its pages that aren't live are projected again in the layers that draft them.
                        ids.UnionWith(await AllAsync(ctx, renamed.GetValueOrDefault(rerouted, rerouted), EntryScope.Active, ct).ConfigureAwait(false));
                    }
                    else
                    {
                        // So are the site's drafts, of every type a route comes from (a type the plan renames is locked whole above).
                        ids.UnionWith(await ctx.Content.GetDraftedEntriesAsync(null, RoutedTypes(ctx.Schema), ct).ConfigureAwait(false));
                    }
                    break;
                case SchemaActionKind.CreateIndex or SchemaActionKind.DropIndex or SchemaActionKind.DropSearchDocuments or SchemaActionKind.PurgeType:
                    break;
                case SchemaActionKind.RemoveSite:
                    // Nothing outside the site refers to its entries (the analysis refuses that), so its own are all it writes.
                    ids.UnionWith(await ctx.Content.GetSiteEntryIdsAsync(action.Site!, ct).ConfigureAwait(false));
                    break;
                case SchemaActionKind.RenameGroup:
                    ids.UnionWith((await ctx.Content.GetEntriesNamingGroupAsync(action.From!, int.MaxValue, takenDown: true, ct).ConfigureAwait(false)).Entries);
                    break;
                case SchemaActionKind.RecomputeVisibility:
                {
                    // The type's entries and the placed pages under them (their effective visibility follows), and the pages drafted under any of these.
                    var own = new HashSet<Guid>(await AllAsync(ctx, renamed.GetValueOrDefault(action.Type!, action.Type!), EntryScope.All, ct).ConfigureAwait(false));
                    own.UnionWith((await ctx.Content.GetVisibilityTreeAsync(own, ct).ConfigureAwait(false)).Select(r => r.EntryId));
                    ids.UnionWith(own);
                    ids.UnionWith(await ctx.Content.GetDraftedChildrenAsync(own, ct).ConfigureAwait(false));
                    break;
                }
                default:
                    ids.UnionWith(await AllAsync(ctx, renamed.GetValueOrDefault(action.Type!, action.Type!), EntryScope.All, ct).ConfigureAwait(false));
                    break;
            }
        }
        return ids;
    }

    private static async ValueTask<List<Guid>> AllAsync(OperationContext ctx, string type, EntryScope scope, CancellationToken ct)
    {
        var all = new List<Guid>();
        for (Guid? after = null; ;)
        {
            var page = await ctx.Content.GetEntryIdsAsync(type, scope, after, 1000, ct).ConfigureAwait(false);
            all.AddRange(page);
            if (page.Count < 1000)
            {
                return all;
            }
            after = page[^1];
        }
    }

    private static async ValueTask RunAsync(OperationContext ctx, SchemaPlan plan, SchemaAction action, List<string> tags, ISet<Guid> narrowed, ContentSchema? applied,
        Judgement judged, bool removes, CancellationToken ct)
    {
        switch (action.Kind)
        {
            case SchemaActionKind.CreateIndex:
                await ctx.Session.Schema.CreateFieldIndexAsync(action.Index!, action.Type!, action.Field!, action.Method ?? "btree", action.SortKeyIndex, ct).ConfigureAwait(false);
                break;
            case SchemaActionKind.DropIndex:
                await ctx.Session.Schema.DropFieldIndexAsync(action.Index!, ct).ConfigureAwait(false);
                break;
            case SchemaActionKind.RefreshSortKeys:
                await ctx.Content.RefreshSortKeysAsync(ctx.Schema, action.Type!, ct).ConfigureAwait(false);
                tags.AddRange(ListingTags(ctx, action.Type!));
                break;
            case SchemaActionKind.RenameTypeKey:
                await ctx.Content.RenameTypeKeyAsync(action.From!, action.Type!, ct).ConfigureAwait(false);
                if (ctx.Schema.FindType(action.Type!) is { CanBeEntry: true })
                {
                    // Responses name the type wherever they show its entries, reference stubs and trees included, which carry no tag of theirs.
                    tags.AddRange(SiteTags(ctx));
                    tags.AddRange(ListingTags(ctx, action.Type!));
                }
                break;
            case SchemaActionKind.RebuildDocuments:
                await RebuildAsync(ctx, action.Type!, tags, ct).ConfigureAwait(false);
                break;
            case SchemaActionKind.PruneField:
            {
                var pruned = await ctx.Content.PruneFieldAsync(action.Type!, action.Field!, ct).ConfigureAwait(false);
                if (!removes)
                {
                    JudgeAgain(pruned, judged, id => $"the value of '{action.Type}.{action.Field}' in the entry '{id}'");
                }
                break;
            }
            case SchemaActionKind.PruneType:
                // Whatever was allowed: only deleted entries' content goes, and one made meanwhile isn't deleted.
                JudgeAgain(await ctx.Content.PruneTypeAsync(action.Type!, ct).ConfigureAwait(false), judged, id => $"the drafts of the entry '{id}' of '{action.Type}'");
                break;
            case SchemaActionKind.SetSingletonKeys:
            {
                var type = ctx.Schema.FindType(action.Type!)!;
                var candidates = await SchemaAnalysis.SingletonCandidatesAsync(ctx, ctx.Schema, applied, type.Key, type, ct).ConfigureAwait(false);
                await ctx.Content.SetSingletonKeysAsync([.. candidates.Select(c => c.Entry)], [.. candidates.Select(c => c.Key ?? "")], ct).ConfigureAwait(false);
                break;
            }
            case SchemaActionKind.ClearSingletonKeys:
            {
                var ids = await AllAsync(ctx, action.Type!, EntryScope.All, ct).ConfigureAwait(false);
                await ctx.Content.SetSingletonKeysAsync(ids, [.. ids.Select(_ => (string?)null)], ct).ConfigureAwait(false);
                break;
            }
            case SchemaActionKind.CreateVariants:
                await ForEachBatchAsync(ctx, action.Type!, EntryScope.All, id => VariantCreation.CreateAsync(ctx, id, tags, ct), ct).ConfigureAwait(false);
                break;
            case SchemaActionKind.RewriteDrafts:
                await ForEachBatchAsync(ctx, action.Type!, EntryScope.All, id => RewriteDraftsAsync(ctx, plan, id, applied, judged, ct), ct).ConfigureAwait(false);
                break;
            case SchemaActionKind.RenameGroup:
                await RenameGroupAsync(ctx, action.From!, action.Group!, tags, ct).ConfigureAwait(false);
                break;
            case SchemaActionKind.RecomputeVisibility:
                narrowed.UnionWith(await RecomputeVisibilityAsync(ctx, action.Type!, ct).ConfigureAwait(false));
                break;
            case SchemaActionKind.PurgeType:
                // Every site's responses, and the type's listings.
                foreach (var site in ctx.Schema.Sites)
                {
                    tags.Add($"s:{site.Id}");
                }
                tags.AddRange(ListingTags(ctx, action.Type!));
                break;
            case SchemaActionKind.DropSearchDocuments:
            {
                // Under its earlier keys too, should the plan also rename the type (search documents name the key they were indexed under).
                var type = ctx.Schema.FindType(action.Type!);
                await ctx.Content.DropSearchDocumentsAsync([action.Type!, .. type?.RenamedFrom ?? []], ct).ConfigureAwait(false);
                break;
            }
        }
    }

    /// <summary>
    /// Removes a site (docs/spec/04-schema.md#removing-a-site), whose analysis found nothing of it live: its read and
    /// preview tokens are revoked (voiding approvals given with them, as every revoke does), the grants limited to it go,
    /// webhooks stop filtering on it (one filtered to it alone is disabled, its filter kept), and then its content. The
    /// changesets under way that lose drafts or changes have their approval dropped, as for any change to their content.
    /// </summary>
    private static async ValueTask RemoveSiteAsync(OperationContext ctx, string site, ContentSchema? applied, Tokens.TokenAuthenticator? tokens, List<string> tags,
        Judgement judged, bool removes, CancellationToken ct)
    {
        // The analysis found nothing outside the site referring to its entries, under the publish lock; but a draft write takes
        // neither that nor the entry it refers to, so it is asked again where no new reference can be made until this commits.
        var (referencing, count) = await ctx.Content.HoldSiteEntriesAsync(site, SchemaAnalysis.Sample, ct).ConfigureAwait(false);
        if (count > 0)
        {
            var why = $"Remove site '{site}': refused, {SchemaAnalysis.ReferencedFrom(count)}";
            throw Fail.Usage(UsageReason.NotSupported, $"The schema plan has steps that can't be applied: {why}.",
                "Point those entries elsewhere, then apply the plan again.",
                [.. referencing.Select(id => new ProblemError("/plan", "notSupported", $"{why}: {id}"))]);
        }
        JudgeAgain(await ctx.Content.GetSiteEntryIdsAsync(site, ct).ConfigureAwait(false), judged, id => $"the entry '{id}' of the site '{site}'");
        var revoked = await ctx.Session.Operations.RevokeSiteTokensAsync(site, ctx.Now, ct).ConfigureAwait(false);
        if (revoked.Count > 0)
        {
            await ChangesetReviews.VoidRevokedAsync(ctx, ct).ConfigureAwait(false);
        }
        foreach (var token in revoked)
        {
            Tokens.TokenEvents.Emit(ctx, Events.EventTypes.TokenRevoked, token);
        }
        var removed = await ctx.Session.Identity.DeleteSiteGrantsAsync(site, ct).ConfigureAwait(false);
        var webhooks = (await ctx.Session.Platform.ListWebhooksAsync(ct).ConfigureAwait(false)).Where(w => w.Sites.Contains(site)).ToList();
        if (!removes)
        {
            // Judged with nothing of the site stored. (Its redirects are entries, or made by a publish, which waits for the plan.)
            var made = revoked.Any(t => t.SiteId == site) ? "a token" : removed.Count > 0 ? "a grant" : webhooks.Count > 0 ? "a webhook's filter" : null;
            if (made is not null)
            {
                throw JudgeAgain($"{made} for the site '{site}'");
            }
        }
        foreach (var held in removed.GroupBy(g => (g.UserId, g.Source)))
        {
            // As any change of a user's grants: user.rolesChanged, with the grants of that source before and after.
            var after = (await ctx.Session.Identity.GetGrantsAsync(held.Key.UserId, ct).ConfigureAwait(false)).Where(g => g.Source == held.Key.Source)
                .Select(g => new Access.GrantedRole(g.Role, g.Limits)).ToList();
            Users.UserViews.EmitRolesChanged(ctx, held.Key.UserId, held.Key.Source, [.. after.Concat(held.Select(g => new Access.GrantedRole(g.Role, g.Limits)))], after);
        }
        var holders = removed.Select(g => g.UserId).Distinct(StringComparer.Ordinal).ToList();
        if (tokens is not null && (revoked.Count > 0 || holders.Count > 0))
        {
            ctx.OnCommitted(() =>
            {
                foreach (var token in revoked)
                {
                    tokens.Forget(token.TokenHash);
                }
                foreach (var user in holders)
                {
                    tokens.ForgetUser(user);
                }
            });
        }
        foreach (var webhook in webhooks)
        {
            await ctx.Session.Platform.UpdateWebhookAsync(webhook.Sites.Count == 1
                ? webhook with { Enabled = false, DisabledReason = $"The site '{site}' it was filtered to was removed.", UpdatedAt = ctx.Now }
                : webhook with { Sites = [.. webhook.Sites.Where(s => s != site)], UpdatedAt = ctx.Now }, ct).ConfigureAwait(false);
        }
        var orphans = SchemaAnalysis.OrphanLocales(applied, ctx.Schema, site);
        foreach (var changeset in await ctx.Content.RemoveSiteAsync(site, orphans, ct).ConfigureAwait(false))
        {
            ctx.RecordContentChange(changeset);
        }
        // Whatever still serves the site's responses (or shared entries' in a locale gone with it) drops them.
        tags.Add($"s:{site}");
        tags.AddRange((applied?.FindSite(site)?.Locales ?? []).Select(l => $"r:{site}:{l}"));
    }

    /// <summary>
    /// A visibility group's rename: every stored value that names it, rewritten value by value in the canonical form
    /// (<see cref="VisibilityRule.Rename"/>), read tokens' groups, and the visibilities in events. Readers see the same content as before.
    /// </summary>
    private static async ValueTask RenameGroupAsync(OperationContext ctx, string from, string to, List<string> tags, CancellationToken ct)
    {
        var renames = new Dictionary<string, string>(StringComparer.Ordinal) { [from] = to };
        foreach (var value in await ctx.Content.GetVisibilityValuesNamingAsync(from, ct).ConfigureAwait(false))
        {
            var renamed = VisibilityRule.Parse(value).Rename(renames).Encoded;
            if (renamed != value)
            {
                await ctx.Content.ReplaceVisibilityValueAsync(value, renamed, ct).ConfigureAwait(false);
                await ctx.Platform.ReplaceSyncStateTextAsync(Sync.SyncItems.StateVisibilityText(value), Sync.SyncItems.StateVisibilityText(renamed), ct).ConfigureAwait(false);
            }
        }
        await ctx.Content.RenameTokenGroupAsync(from, to, ct).ConfigureAwait(false);
        await ctx.Content.RenameEventGroupAsync(from, to, ct).ConfigureAwait(false);
        // Responses read with the old name are stale: what restricted content a site has is everywhere, so purge it all.
        tags.AddRange(SiteTags(ctx));
    }

    /// <summary>Every site's every response: <c>s:{site}</c> stands for the whole site in the revalidation contract, and its routes and trees are tagged <c>r:</c> on their own.</summary>
    private static IEnumerable<string> SiteTags(OperationContext ctx) =>
        ctx.Schema.Sites.SelectMany(s => s.Locales.Select(l => $"r:{s.Id}:{l}").Prepend($"s:{s.Id}"));

    /// <summary>
    /// A type's minimum visibility changed: its entries' effective visibility is recomputed (own, the new minimum, the
    /// parent's), written to their documents, and the placed pages under those that changed follow, as publishing does.
    /// An entry that was taken down keeps the one it was last live with, as publishing leaves it. Returns every entry whose
    /// drafts may show another effective visibility now.
    /// </summary>
    private static async ValueTask<IReadOnlyCollection<Guid>> RecomputeVisibilityAsync(OperationContext ctx, string typeKey, CancellationToken ct)
    {
        var type = ctx.Schema.FindType(typeKey);
        var rows = await ctx.Content.GetVisibilityRowsAsync(typeKey, ct).ConfigureAwait(false);
        var parents = await ctx.Content.GetEffectiveVisibilitiesAsync([.. rows.Select(r => r.Row.ParentId).OfType<Guid>().Distinct()], ct).ConfigureAwait(false);
        var known = new Dictionary<Guid, string>();
        var changed = new List<(VisibilityTreeRow Row, string? Site, string Effective)>();
        var takenDown = new List<Guid>();
        foreach (var (row, site) in rows)
        {
            var parent = type is { IsTreePage: true } && row.ParentId is { } p ? parents.GetValueOrDefault(p) : null;
            var effective = Visibilities.Effective(type, row.Visibility, parent).Encoded;
            known[row.EntryId] = effective;
            if (row.EverPublished && !row.Live)
            {
                takenDown.Add(row.EntryId);
                continue;
            }
            if (effective != row.EffectiveVisibility)
            {
                changed.Add((row, site, effective));
            }
        }
        await ctx.Content.SetEffectiveVisibilityAsync([.. changed.Select(c => (c.Row.EntryId, c.Effective))], ct).ConfigureAwait(false);
        var referrers = await Visibilities.ReferrersAsync(ctx, [.. changed.Select(c => c.Row.EntryId)], ct).ConfigureAwait(false);
        foreach (var (row, site, effective) in changed)
        {
            var locales = site is not null ? ctx.Schema.FindSite(site)?.Locales ?? [] : ctx.Schema.Sites.SelectMany(s => s.Locales);
            var rowReferrers = referrers[row.EntryId].ToList();
            var tags = Visibilities.Tags(ctx.Schema, row.EntryId, row.Type, site, type?.IsPage == true, locales, rowReferrers.Select(r => r.Entry));
            tags = [.. Publishing.WithBudgetTag(ctx.Schema, tags, site is null ? null : [site], allSites: site is null || rowReferrers.Any(r => r.Site is null))];
            Visibilities.Emit(ctx, row.EntryId, row.Type, site, null, row.Visibility, effective, row.EverPublished ? row.EffectiveVisibility : null, tags);
        }
        var followed = new List<Guid>();
        // The pages under them, all at once so a page of the type under another one reads its parent's new value.
        foreach (var site in changed.Where(c => type?.IsTreePage == true).GroupBy(c => c.Site))
        {
            followed.AddRange((await Visibilities.CascadeAsync(ctx, [.. site.Select(c => c.Row.EntryId)], known, new HashSet<Guid>(), site.Key, null, ct).ConfigureAwait(false)).Changed);
        }
        return [.. changed.Select(c => c.Row.EntryId), .. takenDown, .. followed];
    }

    /// <summary>Works through a type's entries a batch at a time (the seam where a resumable run, M3, commits between batches).</summary>
    private static ValueTask ForEachBatchAsync(OperationContext ctx, string type, EntryScope scope, Func<Guid, ValueTask> each, CancellationToken ct) =>
        ForEachBatchAsync(ctx, type, scope, async (IReadOnlyList<Guid> batch) =>
        {
            foreach (var id in batch)
            {
                await each(id).ConfigureAwait(false);
            }
        }, ct);

    private static async ValueTask ForEachBatchAsync(OperationContext ctx, string type, EntryScope scope, Func<IReadOnlyList<Guid>, ValueTask> each, CancellationToken ct)
    {
        for (Guid? after = null; ;)
        {
            var batch = await ctx.Content.GetEntryIdsAsync(type, scope, after, BatchSize, ct).ConfigureAwait(false);
            await each(batch).ConfigureAwait(false);
            if (batch.Count < BatchSize)
            {
                return;
            }
            after = batch[^1];
        }
    }

    /// <summary>
    /// Saves each draft of an entry in the current shape (<see cref="PartSchema.Upgrade"/>, with unknown keys carried):
    /// values under earlier keys move to the current ones, embedded components get their current type key, pruned
    /// values go. A draft that is already in shape isn't written. A plan that gives a key to another field rewrites the drafts,
    /// so what is under a key is what it meant before this one.
    /// </summary>
    private static async ValueTask RewriteDraftsAsync(OperationContext ctx, SchemaPlan plan, Guid id, ContentSchema? applied, Judgement judged, CancellationToken ct)
    {
        if (await ctx.Content.GetEntryAsync(id, ct).ConfigureAwait(false) is not { } entry || ctx.Schema.FindType(entry.Type) is not { } type)
        {
            return;
        }
        var history = ctx.Schema.History;
        var asked = applied is null || judged.Entries.Contains(id);
        // An entry made since the plan was judged isn't locked, and can't be once the plan has written (ADR 0022): an edit of it being saved is waited for at its drafts' rows.
        foreach (var stored in await ctx.Content.GetDraftsAsync(id, ct, forUpdate: !judged.Entries.Contains(id)).ConfigureAwait(false))
        {
            var part = type.Part(stored.Locale == PartRow.Invariant);
            var draft = applied is null ? stored : history.Rekey(type, stored, history.RevisionOf(applied.Hash));
            // What it says of a renamed field goes with the value: another field may take the earlier key later.
            draft = EntryLoader.WithCurrentKeys(type, draft);
            var data = part.Carry(part.Upgrade(draft.Data), draft.Data);
            if (!JsonNode.DeepEquals(data, stored.Data) || !draft.ChangedFields.SequenceEqual(stored.ChangedFields))
            {
                // An entry made since the plan was judged is rewritten with the others, unless a value goes from it that the plan was judged to find nowhere:
                // asked as the analysis asks, so judged again the plan finds it.
                foreach (var step in asked ? [] : judged.RemovingNothing)
                {
                    if (await SchemaAnalysis.HoldsRemovedAsync(ctx, plan, step, applied!, (id, SchemaAnalysis.StoredKey(plan, type.Key)), ct).ConfigureAwait(false))
                    {
                        throw JudgeAgain($"the value of '{step.From ?? step.Object ?? step.Type}.{step.Field}' in the entry '{id}'");
                    }
                }
                asked = true;
                await ctx.Content.SaveDraftAsync(draft with { Data = data }, ct).ConfigureAwait(false);
                if (draft.ChangesetId is { } changesetId)
                {
                    // Its content hash changed: an approval of the changeset as it was is dropped.
                    ctx.RecordContentChange(changesetId);
                }
                // A pruned nested reference (an asset in a component, say) leaves the reference index with the value.
                await ctx.Content.ReplaceDraftReferencesAsync(id, draft.Locale, draft.ChangesetId,
                    EntryWrites.DraftReferences(ctx.Schema, part, id, draft.Locale, draft.ChangesetId, data, draft.ChangedFields), ct).ConfigureAwait(false);
            }
        }
        // The published versions keep their stored values (history), but what they reference now is what they read as.
        // The last published versions of unpublished parts are read by where-used too, so they are rewritten as well.
        var parts = await ctx.Content.GetPartsAsync(id, ct).ConfigureAwait(false);
        var published = parts.Where(p => p.PublishedVersionId is not null).Select(p => p.PublishedVersionId!.Value).ToHashSet();
        var unpublished = parts.Where(p => p.PublishedVersionId is null && p.FirstPublishedAt is not null).Select(p => p.Locale).ToList();
        var last = await ctx.Content.GetLastVersionsAsync(id, unpublished, ct).ConfigureAwait(false);
        var versions = await ctx.Content.GetVersionsAsync([.. published.Concat(last.Select(v => v.Id))], ct).ConfigureAwait(false);
        foreach (var version in versions)
        {
            var part = type.Part(version.Locale == PartRow.Invariant);
            var data = ctx.Schema.History.Rekey(type, version.Data, version.SchemaHash);
            var rows = EntryWrites.VersionReferences(ctx.Schema, part, id, version.Locale, version.Id, data)
                .Select(r => r with { Published = published.Contains(version.Id), Latest = true }).ToList();
            await ctx.Content.ReplaceVersionReferencesAsync(version.Id, rows, ct).ConfigureAwait(false);
        }
    }

    /// <summary>A reference prefix's path before and after its pattern's literals changed.</summary>
    /// <param name="Beside">The same entry's other prefixes in the site and locale, where the plan leaves them.</param>
    private sealed record PrefixMove(RouteRow Anchor, string Path, IReadOnlyList<Routing.AnchorMove> Beside);

    /// <summary>
    /// A pattern's literals before a reference segment changed (<c>products/{category}</c> to <c>shop/{category}</c>), or
    /// the site's URL strategy, which gives every path another start: each stored reference prefix of the types, and of
    /// the sites, moves in one row, with one prefix redirect, like a category's slug change.
    /// </summary>
    private static async ValueTask<List<PrefixMove>> PrefixMovesAsync(OperationContext ctx, IReadOnlyCollection<string> types, IReadOnlyCollection<string> sites, CancellationToken ct)
    {
        var moves = new List<PrefixMove>();
        var state = new FutureState(ctx);
        var keys = types.Select(ctx.Schema.FindType).Where(t => t?.Route?.Reference is not null).Select(t => t!.Route!.AnchorKey!).ToHashSet(StringComparer.Ordinal);
        foreach (var site in ctx.Schema.Sites.Where(s => keys.Count > 0 || sites.Contains(s.Id)))
        {
            var anchors = (await ctx.Content.GetAnchorsAsync(site.Id, ct).ConfigureAwait(false)).Where(a => a is { Kind: RouteRow.Anchor, AnchorEntryId: not null });
            foreach (var group in anchors.GroupBy(a => (a.Locale, a.AnchorEntryId!.Value)))
            {
                var there = new List<Routing.AnchorMove>();
                foreach (var anchor in group)
                {
                    var desired = keys.Contains(anchor.AnchorKey!) || sites.Contains(site.Id)
                        ? await Routing.ReferencePrefixAsync(ctx, state, site, anchor.Locale, anchor.AnchorKey!, group.Key.Value, ct).ConfigureAwait(false) : null;
                    there.Add(new Routing.AnchorMove(anchor, desired ?? anchor.Path));
                }
                moves.AddRange(there.Where(m => m.Path != m.Anchor.Path).Select(m => new PrefixMove(m.Anchor, m.Path, [.. there.Where(o => o != m)])));
            }
        }
        return moves;
    }

    /// <summary>
    /// Recomputes the routes of every type and site the plan reroutes in one publish, through the publishing pipeline: old
    /// paths become redirects, events carry the tags, and a collision refuses the plan. In one, since only the end state
    /// counts: a page may take a path another one leaves in the same plan, in another type too. Tree pages go parents first.
    /// </summary>
    private static async ValueTask RerouteAsync(OperationContext ctx, IReadOnlyList<SchemaAction> actions, ContentSchema? applied, List<string> tags, CancellationToken ct)
    {
        if (actions.Count == 0)
        {
            return;
        }
        var types = actions.Where(a => a.Kind == SchemaActionKind.RerouteType).Select(a => a.Type!).ToList();
        // A page under a moved prefix is of a rerouted type (a reference's prefix is its type's) or in a rerouted site (a mount's).
        var rerouted = ChangesetPublishing.Rerouted.Of(ctx.Schema, applied, types, actions.Where(a => a.Kind == SchemaActionKind.RerouteSite).Select(a => a.Site!));
        var ids = new SortedSet<Guid>();
        foreach (var type in types)
        {
            ids.UnionWith(await AllAsync(ctx, type, EntryScope.Live, ct).ConfigureAwait(false));
        }
        var pages = ctx.Schema.Types.Where(t => t.IsPage).Select(t => t.Key).ToList();
        foreach (var action in actions.Where(a => a.Kind == SchemaActionKind.RerouteSite))
        {
            for (Guid? after = null; ;)
            {
                var batch = await ctx.Content.GetLivePagesAsync(action.Site!, pages, after, 1000, ct).ConfigureAwait(false);
                ids.UnionWith(batch);
                if (batch.Count < 1000)
                {
                    break;
                }
                after = batch[^1];
            }
        }

        var moves = await PrefixMovesAsync(ctx, types, [.. actions.Select(a => a.Site).OfType<string>()], ct).ConfigureAwait(false);
        var earlier = new Dictionary<Guid, Dictionary<(string, string), (string Path, bool PrefixTaken)>>();
        var behind = new List<RouteRow>();
        var earlierFallbacks = new Dictionary<Guid, Dictionary<(string, string), string>>();
        if (moves.Count > 0)
        {
            // Where the pages are now: the routes read after the prefixes moved have them where they never were.
            var taken = moves.Select(m => (m.Anchor.SiteId, m.Anchor.Locale, m.Path)).ToHashSet();
            var moved = moves.ToDictionary(m => (m.Anchor.SiteId, m.Anchor.Locale, m.Anchor.AnchorKey, m.Anchor.AnchorEntryId), m => taken.Contains((m.Anchor.SiteId, m.Anchor.Locale, m.Anchor.Path)));
            foreach (var batch in ids.Chunk(BatchSize))
            {
                foreach (var route in (await ctx.Content.GetEntryRoutesAsync(batch, ct).ConfigureAwait(false)).SelectMany(r => r))
                {
                    if (!moved.TryGetValue((route.SiteId, route.Locale, route.AnchorKey, route.AnchorEntryId), out var prefixTaken))
                    {
                        continue;
                    }
                    if (route.Kind == RouteRow.Canonical)
                    {
                        earlier.TryAdd(route.EntryId, []);
                        earlier[route.EntryId][(route.SiteId, route.Locale)] = (route.Path, prefixTaken);
                    }
                    else if (route.Kind == RouteRow.Fallback)
                    {
                        earlierFallbacks.TryAdd(route.EntryId, []);
                        earlierFallbacks[route.EntryId][(route.SiteId, route.Locale)] = route.Path;
                    }
                }
            }
            foreach (var (anchor, path, beside) in moves)
            {
                await Routing.MoveAnchorAsync(ctx, anchor, anchor with { Path = path, CreatedAt = ctx.Now }, beside, behind, ct, own: true).ConfigureAwait(false);
                tags.Add($"a:{anchor.Id}");
                tags.Add($"r:{anchor.SiteId}:{anchor.Locale}");
            }
        }

        var plans = new List<EntryPlan>();
        foreach (var batch in ids.Chunk(BatchSize))
        {
            var inputs = await ctx.Content.GetEntryInputsAsync(batch, ct).ConfigureAwait(false);
            plans.AddRange(batch.Select(id => new EntryPlan(EntryLoader.Load(ctx, inputs[id], null))
            {
                Reroute = true,
                EarlierPaths = earlier.GetValueOrDefault(id),
                EarlierFallbackPaths = earlierFallbacks.GetValueOrDefault(id),
            }));
        }
        if (plans.Count > 0)
        {
            await Publisher.RunAsync(ctx, plans, ct, rerouted, behind).ConfigureAwait(false);
        }
        else
        {
            await Routing.KeepEarlierPathsAsync(ctx, behind, ct).ConfigureAwait(false);
            // Nothing live moves, but a scheduled changeset's pages do.
            var state = new FutureState(ctx) { Reroutes = true };
            await ChangesetPublishing.GuardScheduledAsync(ctx, await ctx.Content.GetScheduledChangesetsAsync(ct).ConfigureAwait(false), state, state, ct, rerouted).ConfigureAwait(false);
        }
    }

    /// <summary>The tags of a type's listings and counts in every site, under its earlier keys too (a plan may also rename it).</summary>
    private static IEnumerable<string> ListingTags(OperationContext ctx, string type) =>
        from site in ctx.Schema.Sites
        from key in new[] { type }.Concat(ctx.Schema.FindType(type)?.RenamedFrom ?? [])
        from locale in site.Locales
        select $"l:{site.Id}:{key}:{locale}";

    /// <summary>Projects the published documents of a type's entries again, a batch at a time. Their drafts follow (<see cref="ApplyAsync"/>).</summary>
    private static async ValueTask RebuildAsync(OperationContext ctx, string type, List<string> tags, CancellationToken ct)
    {
        // What the documents hold is what listings filter and sort on and counts show, and a count's response names no entry.
        tags.AddRange(ListingTags(ctx, type));
        await ForEachBatchAsync(ctx, type, EntryScope.Active, id => RebuildAsync(ctx, id, tags, ct), ct).ConfigureAwait(false);
    }

    /// <summary>The same for some of a type's entries.</summary>
    private static async ValueTask RebuildAsync(OperationContext ctx, string type, IEnumerable<Guid> ids, List<string> tags, CancellationToken ct)
    {
        tags.AddRange(ListingTags(ctx, type));
        foreach (var id in ids)
        {
            await RebuildAsync(ctx, id, tags, ct).ConfigureAwait(false);
        }
    }

    private static async ValueTask RebuildAsync(OperationContext ctx, Guid id, List<string> tags, CancellationToken ct)
    {
        var entry = await ctx.Content.GetEntryAsync(id, ct).ConfigureAwait(false);
        if (entry is { CreatedIn: null })
        {
            // Re-projected published documents can read differently (a pruned value gone): purge the entry's pages.
            tags.Add($"e:{id}");
            await Publishing.ProjectAsync(ctx, await EntryLoader.LoadAsync(ctx, new EntryRef(id), lockEntry: false, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        }
    }
}
