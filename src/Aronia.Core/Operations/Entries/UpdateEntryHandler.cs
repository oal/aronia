using System.Globalization;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Events;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// Replaces one part's fields whole: every field of the part takes the given value or its default. It is a patch of
/// every field of the part, so it follows the same rules (forking, conflicts, references), but needs the exact current
/// revision. Computed values in the input are ignored, so sending back what <c>entries.get</c> returned changes nothing.
/// </summary>
internal sealed class ReplacePartHandler : IOperationHandler<ReplacePart, EntryWriteResult>
{
    public async ValueTask<EntryWriteResult> Handle(ReplacePart op, OperationContext ctx, CancellationToken ct)
    {
        if (op.Entry.Version is not null)
        {
            throw Fail.Usage(UsageReason.BadRef, "A version can only be read.", "Write to the entry's plain id.");
        }
        // The entry is checked in the write target's layer before the part or its field names are looked at.
        var target = await WriteTargets.ResolveAsync(ctx, op.Changeset, op.Target, ct, entry: op.Entry.Id).ConfigureAwait(false);
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct, layer: target.Layer).ConfigureAwait(false);
        var type = loaded.Type;
        var invariant = op.Locale == "invariant";
        if (!invariant && !type.HasVariants)
        {
            throw Fail.Usage(UsageReason.BadInput, $"'{type.Key}' has no localized fields, so its only part is 'invariant'.", "Use parts/invariant.");
        }
        var part = type.Part(invariant);
        var newVariant = !invariant && loaded.Variant(op.Locale) is null;
        IReadOnlyList<ChangeRow>? entryChanges = null;
        if (newVariant && type.HasMatchedList && target.Changeset is not null)
        {
            entryChanges = ctx.PlanEntries is { } planned
                ? await planned.ChangesAsync(ctx, loaded.Entry.Id, ct).ConfigureAwait(false)
                : await ctx.Content.GetEntryChangesAsync(loaded.Entry.Id, ct).ConfigureAwait(false);
        }
        var set = new JsonObject();
        foreach (var (key, _) in op.Fields)
        {
            if (part.FindField(key) is null && !type.Computed.Any(c => c.Key == key))
            {
                var elsewhere = type.FindField(key) is not null;
                throw Fail.Usage(UsageReason.UnknownField,
                    elsewhere ? $"'{key}' isn't in the {(invariant ? "invariant part" : "variant")}; it belongs to the {(invariant ? "variants" : "invariant part")}."
                        : $"'{type.Key}' has no field '{key}'.",
                    $"The part's fields are: {string.Join(", ", part.Fields.Select(f => f.Key))}.",
                    [new ProblemError("/fields/" + key, "unknownField", $"Not a field of this part")]);
            }
        }
        foreach (var field in part.Fields)
        {
            set[field.Key] = op.Fields.TryGetPropertyValue(field.Key, out var value)
                ? value?.DeepClone()
                : field.CreateDefault();
        }
        if (newVariant && type.HasMatchedList)
        {
            new MatchedWrites.Context(ctx.Schema, loaded, target, entryChanges, ctx).SeedNewVariant(op.Locale, set, op.Fields);
        }
        var update = new UpdateEntry
        {
            Entry = op.Entry,
            Locale = invariant ? null : op.Locale,
            Set = set,
            BaseRevision = op.BaseRevision,
            Changeset = op.Changeset,
            Target = op.Target,
        };
        return await UpdateEntryHandler.ApplyAsync(update, ctx, ct, exactRevision: true).ConfigureAwait(false);
    }
}

internal sealed class UpdateEntryHandler : IOperationHandler<UpdateEntry, EntryWriteResult>
{
    /// <summary>
    /// A patch that names a locale but sets only invariant fields changes them for every locale: often a translation
    /// written to a type (or fields) that isn't localized, which overwrites the default locale's text.
    /// </summary>
    internal static IEnumerable<WriteWarning> InvariantOnly(ContentTypeSchema type, UpdateEntry op)
    {
        if ((op.Locale ?? op.Entry.Locale) is not { } locale || op.Set is not { Count: > 0 } set)
        {
            yield break;
        }
        var keys = set.Select(p => p.Key.Split('.', '[')[0]).Distinct(StringComparer.Ordinal).ToList();
        var localized = type.Fields.Where(f => f.Localized).ToList();
        if (keys.Any(key => localized.Any(f => f.GoesBy(key))))
        {
            yield break;
        }
        yield return new WriteWarning("invariantFields", null,
            $"The locale '{locale}' was given, but {string.Join(", ", keys.Select(k => $"'{k}'"))} {(keys.Count == 1 ? "is" : "are")} invariant: the value is the same in every locale" +
            (localized.Count == 0 ? $", since '{type.Key}' has no localized fields." : "."));
    }

    public ValueTask<EntryWriteResult> Handle(UpdateEntry op, OperationContext ctx, CancellationToken ct) => ApplyAsync(op, ctx, ct, exactRevision: false);

    /// <summary>What an existing entry's new values are held to beyond the patch itself: a term isn't put under itself, and a keyed singleton keeps its key.</summary>
    internal static async ValueTask CheckValuesAsync(OperationContext ctx, LoadedEntry loaded, string? locale, PatchOutcome outcome, CancellationToken ct)
    {
        var type = loaded.Type;
        if (outcome.ChangedFields.Contains("parent"))
        {
            await EntryWrites.CheckTermParentAsync(ctx, type, loaded.Entry.Id, outcome.Snapshot, ct).ConfigureAwait(false);
        }
        if (type.SingletonKey is { } singletonKey && outcome.ChangedFields.Contains(singletonKey) &&
            !JsonNode.DeepEquals(outcome.Snapshot[singletonKey], loaded.CurrentFields(locale)[singletonKey]))
        {
            throw Fail.Usage(UsageReason.BadInput, $"'{singletonKey}' names this {type.Key} within its site, so it is set when the entry is created and doesn't change.",
                $"Create another {type.Key} with the new '{singletonKey}' instead.", [new ProblemError("/fields/" + singletonKey, "badInput", "Set when created")]);
        }
    }

    /// <summary>
    /// Applies a patch. With <paramref name="exactRevision"/> (a full replacement), the base revision must be the
    /// current one. <paramref name="stored"/> is what the values were copied from, when that isn't the entry as it is.
    /// </summary>
    internal static async ValueTask<EntryWriteResult> ApplyAsync(UpdateEntry op, OperationContext ctx, CancellationToken ct, bool exactRevision, JsonObject? stored = null)
    {
        // The changeset (locked for sharing) before the entry: the lock order every write into a changeset uses.
        var target = await WriteTargets.ResolveAsync(ctx, op.Changeset, op.Target, ct, entry: op.Entry.Id).ConfigureAwait(false);
        // A plan's steps load what the plan read of its entries up front, while nothing wrote them since.
        var loaded = ctx.PlanEntries?.Take(ctx, op.Entry, target.Layer)
            ?? await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct, layer: target.Layer).ConfigureAwait(false);
        var type = loaded.Type;
        var locale = EntryLoader.ResolveLocale(ctx, loaded.Entry, type, op.Locale ?? op.Entry.Locale);
        if (exactRevision && op.BaseRevision != loaded.Revision(locale))
        {
            var (hint, fix) = BaseRevisions.Reread(ctx, loaded, locale, target, "send that sys.revision as baseRevision (or If-Match)", wholePart: true);
            throw Fail.Conflict(ConflictReason.RevisionMismatch,
                $"Replacing a part needs the entry's current revision in {BaseRevisions.View(ctx, target)}, {loaded.Revision(locale)}, not {op.BaseRevision}.",
                hint, extensions: new JsonObject { ["revision"] = loaded.Revision(locale) }, fix: fix);
        }

        var rights = await FieldRights.ForAsync(ctx, loaded, locale, ct).ConfigureAwait(false);
        IReadOnlyList<ChangeRow>? entryChanges = null;
        if (target.Changeset is not null)
        {
            entryChanges = ctx.PlanEntries is { } planned
                ? await planned.ChangesAsync(ctx, loaded.Entry.Id, ct).ConfigureAwait(false)
                : await ctx.Content.GetEntryChangesAsync(loaded.Entry.Id, ct).ConfigureAwait(false);
        }
        // What the write is compared with: what its layer shows.
        MatchedWrites.Context? matched = null;
        var current = loaded.CurrentFields(locale);
        // A variant the write creates starts its matched lists with the items another language has and empty texts
        // (rule 10, as entries.addLocale without from does).
        if (type.HasMatchedList && type.HasVariants && locale is not null && loaded.Variant(locale) is null)
        {
            matched = new MatchedWrites.Context(ctx.Schema, loaded, target, entryChanges, ctx);
            matched.SeedNewVariant(locale, current);
        }

        // Writing into a changeset forks the parts the patch touches, from the published version (or, for a part never
        // published, from the shared draft), unless the changeset already has them.
        var working = loaded;
        // A part the changeset doesn't draft is shown as it was last published (its defaults when never published), and a
        // write is compared with that. The fork takes the shared draft's fields, but not those the write gives whole, which
        // are as given; a list operation or a nested path starts from the shared draft's field, which has what it names.
        HashSet<string>? kept = null;
        JsonObject? shared = null;
        // A fork made before the patch is known to change anything: it is made again with the entry's next revision
        // only when the patch changes something, so a write that changes nothing takes no revision.
        Func<long, IEnumerable<PartState>, IReadOnlySet<string>?, LoadedEntry>? fork = null;
        List<PartState> touched = [];
        if (target.Changeset is { } changeset)
        {
            touched = TouchedParts(loaded, locale, op);
            var changes = entryChanges!.Where(c => c.ChangesetId == changeset.Id).ToList();
            if (NewVariant(loaded, locale, op))
            {
                // A variant the write creates is drafted too: not in a changeset that deletes or unpublishes the entry.
                Forking.EnsureNotTakenDown(new PartState(type.Variant, new PartRow(loaded.Entry.Id, locale!, null, null, null, 0, [], ctx.Now, ctx.Now), null, null), changes);
            }
            if (touched.Any(p => p.Draft is null))
            {
                foreach (var part in touched)
                {
                    Forking.EnsureNotTakenDown(part, changes);
                }
                // The fork's values don't depend on the revision, which only marks what it changed.
                fork = (revision, parts, keep) => Forking.ForkForWrite(ctx, loaded, parts, changes, revision, keep);
                if (touched.Any(ForkChangesView))
                {
                    shared = fork(loaded.Entry.Revision + 1, touched, null).CurrentFields(locale);
                    kept = WholeFields(type, op);
                    working = fork(loaded.Entry.Revision + 1, touched, kept);
                }
            }
            else
            {
                foreach (var part in touched)
                {
                    Forking.EnsureNotTakenDown(part, changes);
                }
            }
        }
        PatchOutcome outcome;
        JsonObject writerBefore;
        if (kept is null)
        {
            var set = FieldOps.Apply(type, current, op.Set, op.Ops, op.Unset);
            outcome = await EntryWrites.PatchAsync(ctx, working, current, set, op.Unset, rights, ct, stored, ctx.PlanEntries?.Heads).ConfigureAwait(false);
            writerBefore = current;
        }
        else
        {
            (outcome, writerBefore) = await PatchForkAsync(op, ctx, working, current, shared!, locale, kept, rights, stored, ct).ConfigureAwait(false);
        }
        await CheckBaseRevisionAsync(ctx, op, loaded, locale, target, current, outcome, ct).ConfigureAwait(false);
        await CheckValuesAsync(ctx, working, locale, outcome, ct).ConfigureAwait(false);

        if (outcome.Changes.Count == 0)
        {
            var drafts = loaded.PartsFor(locale).Where(p => p.Draft is not null).ToList();
            var unchangedDraft = drafts.Count == 0 ? null : DraftCompletion.DraftInfo(drafts, drafts.Max(d => d.Draft!.Revision));
            return new EntryWriteResult
            {
                Entry = await EntryLoader.BuildViewAsync(ctx, loaded, locale, ct, unchangedDraft?.Conflicts).ConfigureAwait(false),
                Target = target.ToResult(),
                Draft = unchangedDraft,
                Changes = [],
                Warnings = [.. await EntryLoader.WarningsAsync(ctx, type, current, ct).ConfigureAwait(false), .. outcome.Notes, .. InvariantOnly(type, op)],
                Links = new WriteLinks(null, null, null),
                Undo = null,
                Unchanged = true,
                DryRun = ctx.DryRun,
            };
        }

        // Rule 1: a write that starts from the shared draft brings every language with a shared draft along.
        List<string> entering = [];
        List<string> companions = [];
        List<string> existing = [];
        if (target.Changeset is { } enteringChangeset && type.HasMatchedList && type.HasVariants && locale is not null
            && !ctx.MatchedCarryDisabled
            && loaded.Variant(locale) is { Draft: null, Published: null, SharedDraft: not null }
            && touched.Any(p => !p.IsInvariant && p.Locale == locale))
        {
            entering = [locale, .. MatchedWrites.ComingAlong(loaded, entryChanges ?? [], [locale])];
            companions = [.. entering.Where(l => l != locale)];
            existing = [.. loaded.Variants.Values.Where(p => p.Draft is not null && !entering.Contains(p.Locale, StringComparer.Ordinal))
                .Select(p => p.Locale).Order(StringComparer.Ordinal)];
            await MatchedWrites.RequireEnteringAsync(ctx, loaded, enteringChangeset.Id, entering, sharedLayer: false, ct).ConfigureAwait(false);
            if (companions.Count > 0)
            {
                MatchedWrites.WarnEntering(ctx, companions, [locale]);
            }
        }

        // What this write carries to the entry's other languages (the fields the patch touched; a changeset's fork may
        // bring other shared-draft fields into its view without this write changing them).
        var carryPlan = MatchedWrites.CarryPlan.None;
        IReadOnlySet<string>? touchedFieldKeys = null;
        if (type.HasMatchedList)
        {
            touchedFieldKeys = TouchedFields(type, op).Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
            var carryContext = matched ?? new MatchedWrites.Context(ctx.Schema, loaded, target, entryChanges, ctx);
            carryPlan = carryContext.Plan(locale, writerBefore, outcome.Snapshot, touchedFieldKeys);
        }

        var completed = await DraftCompletion.CompleteAsync(ctx, target, loaded.Entry.Id, revision =>
        {
            if (fork is not null)
            {
                // A part this write leaves as the changeset shows it isn't forked: the shared draft's other fields would come with it.
                working = fork(revision, touched.Where(p => outcome.ChangedFields.Any(f => p.Schema.FindField(f) is not null)), kept);
            }
            var writes = new List<DraftCompletion.PartWrite>();
            foreach (var schema in new[] { type.Invariant, type.Variant })
            {
                var fields = outcome.ChangedFields.Where(f => schema.FindField(f) is not null).ToList();
                var part = schema.IsInvariant ? working.Invariant : working.Variant(locale);
                var beforeFork = schema.IsInvariant ? loaded.Invariant : loaded.Variant(locale);
                var forkChanged = part is { Draft: not null } && loaded.AllParts.FirstOrDefault(p => p.Locale == part.Locale)?.Draft is null
                    ? schema.ChangedFields(part.CurrentFields, loaded.AllParts.First(p => p.Locale == part.Locale).CurrentFields)
                    : [];
                if (fields.Count == 0 && forkChanged.Count == 0)
                {
                    continue;
                }

                // Writing a locale the entry has no variant in yet creates the variant.
                if (part is null)
                {
                    var row = new PartRow(loaded.Entry.Id, locale!, null, null, null, 0, [], ctx.Now, ctx.Now);
                    var created = new PartState(schema, row, null, null) { Layer = target.Layer };
                    if (target.Layer is not null)
                    {
                        created = Forking.Fork(ctx, created, null, revision, out _);
                    }
                    writes.Add(carryPlan.WriterCheckpoint(new DraftCompletion.PartWrite(created, outcome.Snapshot, fields.Concat(forkChanged), fields)
                    {
                        RowFields = fields,
                        InsertPart = true,
                        VariantCreated = new VariantCreatedPayload(locale!, null),
                        CheckpointPart = beforeFork,
                    }, schema, writerBefore));
                    continue;
                }

                writes.Add(carryPlan.WriterCheckpoint(new DraftCompletion.PartWrite(part, outcome.Snapshot, fields.Concat(forkChanged), fields)
                {
                    RowFields = fields,
                    CheckpointPart = beforeFork,
                }, schema, writerBefore));
            }
            foreach (var companion in companions)
            {
                var companionPart = loaded.Variant(companion)!;
                var forkedPart = Forking.Fork(ctx, companionPart, Forking.FromShared, revision, out _);
                var changed = forkedPart.Draft!.ChangedFields;
                writes.Add(new DraftCompletion.PartWrite(forkedPart, forkedPart.CurrentFields, changed, changed)
                {
                    RowFields = changed,
                    CarriedOnly = forkedPart.Draft.CarriedOnly,
                });
            }
            var enteringPlan = entering.Count > 0;
            return new ValueTask<DraftCompletion.Plan>(new DraftCompletion.Plan(working, working.CurrentParent, writes,
                enteringPlan ? null : carryPlan, DraftLocale: locale)
            {
                ReadPlanChanges = true,
                Entering = enteringPlan ? entering : null,
                Existing = existing,
                EnteringSource = enteringPlan ? locale : null,
            });
        }, ct).ConfigureAwait(false);
        var after = completed.Loaded;
        var savedDraft = completed.Draft;
        var otherLocales = completed.OtherLocales.Where(o => o.Locale != locale).ToList();
        foreach (var companion in companions)
        {
            if (otherLocales.All(o => o.Locale != companion))
            {
                otherLocales.Add(new OtherLocale(companion, completed.Revision, after.Variant(companion)?.Draft?.ChangedFields ?? []));
            }
        }
        otherLocales = [.. otherLocales.DistinctBy(o => o.Locale).OrderBy(o => o.Locale, StringComparer.Ordinal)];
        return new EntryWriteResult
        {
            Entry = await EntryLoader.BuildViewAsync(ctx, after, locale, ct, savedDraft?.Conflicts).ConfigureAwait(false),
            Target = target.ToResult(),
            Draft = savedDraft,
            Changes = outcome.Changes,
            OtherLocales = otherLocales,
            Warnings = [.. await EntryLoader.WarningsAsync(ctx, type, kept is null ? outcome.Snapshot : after.CurrentFields(locale), ct).ConfigureAwait(false), .. outcome.Notes, .. InvariantOnly(type, op)],
            Links = new WriteLinks(null, null, null),
            Undo = Undo(loaded.Entry.Id, locale, current, outcome, completed.Revision, target, rights),
            Unchanged = false,
            DryRun = ctx.DryRun,
        };
    }

    /// <summary>
    /// Writes a set of top-level fields into several languages of one entry as one write through
    /// <see cref="DraftCompletion.CompleteAsync"/>: one revision for every part, each locale's own part saved with its
    /// own rights, lease, draft event and projection (components.extract and components.inline on a matched list do the
    /// same thing in every language). The result's <c>otherLocales</c> names each language written besides the one asked for.
    /// </summary>
    internal static async ValueTask<EntryWriteResult> ApplyLocalesAsync(OperationContext ctx, ResolvedTarget target, LoadedEntry loaded, string writerLocale,
        IReadOnlyDictionary<string, JsonObject> sets, IReadOnlyDictionary<string, JsonObject>? storedByLocale, CancellationToken ct)
    {
        var type = loaded.Type;
        var entryId = loaded.Entry.Id;
        IReadOnlyList<ChangeRow>? entryChanges = target.Changeset is { } layer
            ? (ctx.PlanEntries is { } planned ? await planned.ChangesAsync(ctx, entryId, ct).ConfigureAwait(false) : await ctx.Content.GetEntryChangesAsync(entryId, ct).ConfigureAwait(false))
            : null;
        var ordered = new List<string>();
        if (sets.ContainsKey(writerLocale))
        {
            ordered.Add(writerLocale);
        }
        ordered.AddRange(sets.Keys.Where(l => l != writerLocale).Order(StringComparer.Ordinal));

        // A grant limited to some languages changes all of them or none: refused whole, naming every language it leaves out.
        if (!EntryLimits.Unlimited(ctx))
        {
            var refused = new List<string>();
            foreach (var locale in ordered)
            {
                var place = await EntryLimits.PlaceAsync(ctx, loaded, [locale], ct).ConfigureAwait(false);
                if (ctx.Policy.AuthorizeEntries(ctx.Actor, ctx.Operation, ctx.LimitPermissions, [place]) is { } refusal)
                {
                    if (refusal.Code != ProblemCode.Refused || refusal.Reason != "missingPermission")
                    {
                        throw new ProblemException(refusal);
                    }
                    refused.Add(locale);
                }
            }
            if (refused.Count > 0)
            {
                var fields = sets.Values.SelectMany(set => set.Select(p => p.Key)).Select(EntryWrites.TopField).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
                MatchedWrites.RefuseForLocales(ctx, loaded, refused, fields, Access.Permissions.ContentWrite);
            }
        }

        var plans = new List<(string Locale, PatchOutcome Outcome, PartState Part, JsonObject Current)>();
        PatchOutcome? writerOutcome = null;
        JsonObject? writerBefore = null;
        FieldRights? writerRights = null;
        foreach (var locale in ordered)
        {
            var part = loaded.Variant(locale);
            if (part is null)
            {
                throw Fail.Usage(UsageReason.BadPath, $"The entry has no '{locale}' variant to write the component into.", "Add the variant first, or write in a language the entry has.");
            }
            if (target.Layer is not null)
            {
                Forking.EnsureNotTakenDown(part, entryChanges ?? []);
            }
            var current = loaded.WriterFields(locale);
            var rights = await FieldRights.ForAsync(ctx, loaded, locale, ct).ConfigureAwait(false);
            var outcome = await EntryWrites.PatchAsync(ctx, loaded, current, sets[locale], null, rights, ct, storedByLocale?.GetValueOrDefault(locale), ctx.PlanEntries?.Heads)
                .ConfigureAwait(false);
            if (locale == writerLocale)
            {
                (writerOutcome, writerBefore, writerRights) = (outcome, current, rights);
            }
            if (outcome.ChangedFields.Count == 0)
            {
                continue;
            }
            plans.Add((locale, outcome, part, current));
        }
        if (plans.Count == 0)
        {
            var unchanged = loaded.PartsFor(writerLocale).Where(p => p.Draft is not null).ToList();
            var unchangedDraft = unchanged.Count == 0 ? null : DraftCompletion.DraftInfo(unchanged, unchanged.Max(d => d.Draft!.Revision));
            return new EntryWriteResult
            {
                Entry = await EntryLoader.BuildViewAsync(ctx, loaded, writerLocale, ct, unchangedDraft?.Conflicts).ConfigureAwait(false),
                Target = target.ToResult(),
                Draft = unchangedDraft,
                Changes = [],
                Warnings = [.. await EntryLoader.WarningsAsync(ctx, type, loaded.CurrentFields(writerLocale), ct).ConfigureAwait(false)],
                Links = new WriteLinks(null, null, null),
                Undo = null,
                Unchanged = true,
                DryRun = ctx.DryRun,
            };
        }
        var completed = await DraftCompletion.CompleteAsync(ctx, target, entryId, revision =>
        {
            var writes = new List<DraftCompletion.PartWrite>();
            foreach (var plan in plans)
            {
                var part = plan.Part;
                if (target.Layer is not null && part.Draft is null)
                {
                    part = Forking.Fork(ctx, part, null, revision, out _);
                }
                writes.Add(new DraftCompletion.PartWrite(part, plan.Outcome.Snapshot, plan.Outcome.ChangedFields, plan.Outcome.ChangedFields)
                {
                    RowFields = plan.Outcome.ChangedFields,
                });
            }
            return new ValueTask<DraftCompletion.Plan>(new DraftCompletion.Plan(loaded, loaded.CurrentParent, writes, DraftLocale: writerLocale));
        }, ct).ConfigureAwait(false);
        var after = completed.Loaded;
        var otherLocales = plans.Where(p => p.Locale != writerLocale)
            .Select(p => new OtherLocale(p.Locale, completed.Revision, after.Variant(p.Locale)?.Draft?.ChangedFields ?? []))
            .ToList();
        return new EntryWriteResult
        {
            Entry = await EntryLoader.BuildViewAsync(ctx, after, writerLocale, ct, completed.Draft?.Conflicts).ConfigureAwait(false),
            Target = target.ToResult(),
            Draft = completed.Draft,
            Changes = writerOutcome?.Changes ?? [],
            OtherLocales = otherLocales,
            Warnings = [.. await EntryLoader.WarningsAsync(ctx, type, after.CurrentFields(writerLocale), ct).ConfigureAwait(false), .. (writerOutcome?.Notes ?? [])],
            Links = new WriteLinks(null, null, null),
            Undo = writerOutcome is not null && writerBefore is not null && writerRights is not null
                ? Undo(entryId, writerLocale, writerBefore, writerOutcome, completed.Revision, target, writerRights)
                : null,
            Unchanged = false,
            DryRun = ctx.DryRun,
        };
    }

    /// <summary>
    /// A patch of a part the changeset forks from the shared draft with this write. <paramref name="working"/> is the entry
    /// with the fork (the <paramref name="whole"/> fields as shown), <paramref name="shown"/> what the changeset shows until
    /// then, <paramref name="shared"/> the shared draft's view. The outcome is relative to <paramref name="shown"/>: the
    /// fields the patch names whose value differs from it, although the snapshot has the fork's other fields too.
    /// </summary>
    private static async ValueTask<(PatchOutcome Outcome, JsonObject Before)> PatchForkAsync(UpdateEntry op, OperationContext ctx, LoadedEntry working, JsonObject shown, JsonObject shared,
        string? locale, HashSet<string> whole, FieldRights rights, JsonObject? stored, CancellationToken ct)
    {
        var type = working.Type;
        var before = working.CurrentFields(locale);
        var start = (JsonObject)before.DeepClone();
        foreach (var field in (op.Set ?? []).Select(p => (Field: FindField(type, p.Key), p.Value))
            .Where(g => g.Field is { } f && whole.Contains(f.Key) && JsonNode.DeepEquals(shown[f.Key], f.CreateDefault()) && !EntryWrites.LooseEquals(g.Value, shown[f.Key]))
            .Select(g => g.Field!.Key))
        {
            // The changeset shows nothing there, so what the write gives builds on the shared draft's value, if any: its items
            // keep their keys, and read-only fields inside it that the write leaves out keep their values.
            start[field] = shared[field]?.DeepClone();
        }
        var set = FieldOps.Apply(type, start, op.Set, op.Ops, op.Unset);
        var patched = await EntryWrites.PatchAsync(ctx, working, start, set, op.Unset, rights, ct, stored, ctx.PlanEntries?.Heads, new HeldValues(before, shown, shared)).ConfigureAwait(false);

        var snapshot = patched.Snapshot;
        var changes = new List<FieldChange>();
        var changed = new List<string>();
        foreach (var field in TouchedFields(type, op).Distinct())
        {
            var key = field.Key;
            if (JsonNode.DeepEquals(snapshot[key], shown[key]))
            {
                if (IsFixed(type, field))
                {
                    // A field that can't change, sent back as shown: the fork has the shared draft's, as of a field not named.
                    snapshot[key] = before[key]?.DeepClone();
                }
                continue;
            }
            changed.Add(key);
            if (JsonNode.DeepEquals(start[key], shown[key]))
            {
                changes.AddRange(patched.Changes.Where(c => EntryWrites.ChangedField(c.Path) == key));
            }
            else
            {
                FieldChanges.Of(field, key, shown[key], snapshot[key], item: false, changes);
            }
        }
        return (patched with { Snapshot = snapshot, Changes = changes, ChangedFields = changed }, (JsonObject)start.DeepClone());
    }

    /// <summary>
    /// The top-level fields a patch gives whole (set or unset), without those that can't change (read-only fields and a
    /// singleton's key): the fork takes these from the shared draft, whether the write sends them as shown or as they are there.
    /// </summary>
    private static HashSet<string> WholeFields(ContentTypeSchema type, UpdateEntry op) =>
        [.. (op.Set?.Select(p => p.Key) ?? []).Concat(op.Unset ?? []).Where(path => EntryWrites.TopField(path) == path)
            .Select(path => FindField(type, path)).OfType<FieldSchema>().Where(f => !IsFixed(type, f)).Select(f => f.Key)];

    /// <summary>Whether no write changes the field: it is read-only, or a singleton's key.</summary>
    private static bool IsFixed(ContentTypeSchema type, FieldSchema field) => EntryWrites.ReadOnly(field) || field.Key == type.SingletonKey;

    /// <summary>The top-level fields a patch names.</summary>
    private static List<FieldSchema> TouchedFields(ContentTypeSchema type, UpdateEntry op) =>
        [.. (op.Set?.Select(p => p.Key) ?? []).Concat(op.Unset ?? []).Concat(op.Ops?.Select(o => o.Path) ?? [])
            .Select(path => FieldOf(type, path)).OfType<FieldSchema>()];

    /// <summary>
    /// A field by its key, or by an earlier key it was renamed from (input may name it so). A key that is a computed value's now is no field's:
    /// what a reader got, computed values included, can be given back as input.
    /// </summary>
    internal static FieldSchema? FindField(ContentTypeSchema type, string key) =>
        type.FindField(key) ?? (type.Computed.Any(c => c.Key == key) ? null : type.Fields.FirstOrDefault(f => f.RenamedFrom.Contains(key)));

    /// <summary>
    /// The top-level field a path is in, named as in <see cref="FindField"/>. Only a computed value's whole key is no field's: a path
    /// further in, by the earlier key, is the renamed field's, as <c>Drafts.Prepare</c> writes it.
    /// </summary>
    internal static FieldSchema? FieldOf(ContentTypeSchema type, string path)
    {
        var top = EntryWrites.TopField(path);
        return top == path ? FindField(type, path) : type.FindField(top) ?? type.Fields.FirstOrDefault(f => f.RenamedFrom.Contains(top));
    }

    /// <summary>Whether the patch writes localized fields in a locale the entry has no variant in yet (the write creates it).</summary>
    private static bool NewVariant(LoadedEntry loaded, string? locale, UpdateEntry op) =>
        loaded.Type.HasVariants && locale is not null && loaded.Variant(locale) is null && TouchedFields(loaded.Type, op).Any(f => f.Localized);

    /// <summary>
    /// Whether forking <paramref name="part"/> into its changeset changes what the changeset's view of it shows, so the
    /// patch must be compared with the fork. A part the changeset has no draft of shows its base (the published version,
    /// else the last one, else the defaults), and its fork copies that base with no changed fields, which shows the same
    /// values (<see cref="Forking.Fork"/>), unless the part isn't published and has a shared draft, whose changed fields the
    /// fork takes (all but those the patch gives whole). Otherwise the patch is compared with the view as loaded, and the
    /// fork is made only when the patch changes something.
    /// </summary>
    private static bool ForkChangesView(PartState part) => part.Draft is null && part.Published is null && part.SharedDraft is not null;

    /// <summary>The parts a patch writes to: the invariant part for invariant fields, the locale's variant for localized ones.</summary>
    private static List<PartState> TouchedParts(LoadedEntry loaded, string? locale, UpdateEntry op)
    {
        var fields = TouchedFields(loaded.Type, op);
        var parts = new List<PartState>();
        if (fields.Any(f => !f.Localized || !loaded.Type.HasVariants))
        {
            parts.Add(loaded.Invariant);
        }
        if (loaded.Type.HasVariants && fields.Any(f => f.Localized) && loaded.Variant(locale) is { } variant)
        {
            parts.Add(variant);
        }
        return parts;
    }

    /// <summary>
    /// A patch applies when the draft moved on since the caller's revision, as long as none of the top-level fields it
    /// changes changed since then. Identical values are never a conflict. A component list counts as one field. A revision
    /// written in another layer says nothing about what this one showed, so a patch that changes something is refused with it.
    /// </summary>
    private static async ValueTask CheckBaseRevisionAsync(OperationContext ctx, UpdateEntry op, LoadedEntry loaded, string? locale, ResolvedTarget target, JsonObject current,
        PatchOutcome outcome, CancellationToken ct)
    {
        if (op.BaseRevision is not { } baseRevision)
        {
            return;
        }
        var revision = loaded.Revision(locale);
        if (baseRevision > revision)
        {
            var (hint, fix) = BaseRevisions.Reread(ctx, loaded, locale, target, "send that sys.revision as baseRevision");
            throw Fail.Conflict(ConflictReason.RevisionMismatch,
                $"The base revision {baseRevision} is newer than the entry's revision in {BaseRevisions.View(ctx, target)}, {revision}.", hint, fix: fix);
        }

        var conflicts = outcome.ChangedFields.Where(f => loaded.FieldRevision(f, locale) > baseRevision).ToList();
        if (conflicts.Count == 0)
        {
            // Its current revision is this view's own, whoever wrote it: most writes need no look at the log.
            if (baseRevision != revision && outcome.Changes.Count > 0
                && await ctx.Session.Events.IsRevisionOfAnotherLayerAsync(loaded.Entry.Id, baseRevision, target.Layer, ct).ConfigureAwait(false))
            {
                var (hint, fix) = BaseRevisions.Reread(ctx, loaded, locale, target, "send that sys.revision as baseRevision");
                throw Fail.Conflict(ConflictReason.RevisionMismatch,
                    $"The base revision {baseRevision} was read in another view, not in {BaseRevisions.View(ctx, target)}, which is at revision {revision}.", hint, fix: fix);
            }
            return;
        }

        var details = new JsonArray();
        foreach (var field in conflicts)
        {
            details.Add((JsonNode)new JsonObject
            {
                ["field"] = field,
                ["current"] = current[field]?.DeepClone(),
                ["yours"] = outcome.Snapshot[field]?.DeepClone(),
            });
        }
        var (reread, read) = BaseRevisions.Reread(ctx, loaded, locale, target, "decide which values to keep, and send the patch with that sys.revision as baseRevision");
        var conflict = Fail.Conflict(ConflictReason.FieldConflict,
            $"{string.Join(", ", conflicts.Select(c => $"'{c}'"))} changed in {BaseRevisions.View(ctx, target)} since revision {baseRevision.ToString(CultureInfo.InvariantCulture)}.",
            reread,
            [.. conflicts.Select(c => new ProblemError("/set/" + c, "fieldConflict", $"'{c}' changed since revision {baseRevision}"))],
            new JsonObject { ["fields"] = details, ["revision"] = revision }, read);
        throw new ProblemException(conflict.Problem with { EntryType = loaded.Type.Key });
    }

    /// <summary>
    /// An update that sets the changed top-level fields back to what they were, but for what the actor can't change and the
    /// write took from the shared draft: the undo leaves that out, so it stays. Null when there is nothing else to put back.
    /// </summary>
    private static UndoCall? Undo(Guid entryId, string? locale, JsonObject before, PatchOutcome outcome, long revision, ResolvedTarget target, FieldRights rights)
    {
        var set = new JsonObject();
        foreach (var field in outcome.ChangedFields)
        {
            set[field] = before[field]?.DeepClone();
        }
        rights.LeaveOut(set, outcome.Snapshot);
        if (set.Count == 0)
        {
            return null;
        }
        var input = new JsonObject
        {
            ["entry"] = entryId.ToString(),
            ["set"] = set,
            ["baseRevision"] = revision,
        };
        if (locale is not null)
        {
            input["locale"] = locale;
        }
        if (target.Changeset is { } changeset)
        {
            input["changeset"] = changeset.Id.ToString();
        }
        else
        {
            input["target"] = "shared";
        }
        return new UndoCall("entries.update", input);
    }
}
