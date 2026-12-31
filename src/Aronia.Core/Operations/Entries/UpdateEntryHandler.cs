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
        ctx.WholePartWrites.Add(loaded.Entry.Id);
        var type = loaded.Type;
        var invariant = op.Locale == "invariant";
        if (!invariant && !type.HasVariants)
        {
            throw Fail.Usage(UsageReason.BadInput, $"'{type.Key}' has no localized fields, so its only part is 'invariant'.", "Use parts/invariant.");
        }
        var part = type.Part(invariant);
        var startsVariant = !invariant && MatchedWrites.StartsFresh(loaded.Variant(op.Locale));
        IReadOnlyList<ChangeRow>? entryChanges = null;
        if (startsVariant && type.HasMatchedList && target.Changeset is not null)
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
        if (startsVariant && type.HasMatchedList)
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

    public ValueTask<EntryWriteResult> Handle(UpdateEntry op, OperationContext ctx, CancellationToken ct)
    {
        if (op.Ops?.Any(o => o.Op == "move") == true)
        {
            ctx.WholePartWrites.Add(op.Entry.Id);
        }
        return ApplyAsync(op, ctx, ct, exactRevision: false);
    }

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
        var originalLoaded = loaded;
        var type = loaded.Type;
        var locale = EntryLoader.ResolveLocale(ctx, loaded.Entry, type, op.Locale ?? op.Entry.Locale);
        var restored = await ReadRestoreTextsAsync(ctx, loaded, locale, op.RestoreTexts, ct).ConfigureAwait(false);
        if (exactRevision && op.BaseRevision != loaded.Revision(locale))
        {
            var (hint, fix) = BaseRevisions.Reread(ctx, loaded, locale, target, "send that sys.revision as baseRevision (or If-Match)", wholePart: true);
            throw Fail.Conflict(ConflictReason.RevisionMismatch,
                $"Replacing a part needs the entry's current revision in {BaseRevisions.View(ctx, target)}, {loaded.Revision(locale)}, not {op.BaseRevision}.",
                hint, extensions: new JsonObject { ["revision"] = loaded.Revision(locale) }, fix: fix);
        }

        IReadOnlyList<ChangeRow>? entryChanges = null;
        if (target.Changeset is not null)
        {
            entryChanges = ctx.PlanEntries is { } planned
                ? await planned.ChangesAsync(ctx, loaded.Entry.Id, ct).ConfigureAwait(false)
                : await ctx.Content.GetEntryChangesAsync(loaded.Entry.Id, ct).ConfigureAwait(false);
        }
        var touched = target.Changeset is not null ? TouchedParts(loaded, locale, op) : [];

        // An undo's restoreTexts decides once which languages the write may bring into the changeset: those with a
        // draft there, those it names, and those added since the write it undoes. Nothing else enters.
        var undoneRevision = UndoneRevision(loaded, restored, type, op) ?? op.BaseRevision;
        HashSet<string>? restoreAllowed = null;
        if (restored is not null && target.Layer is not null && type.HasMatchedList && type.HasVariants && locale is not null)
        {
            restoreAllowed = new HashSet<string>(StringComparer.Ordinal) { locale };
            foreach (var variant in loaded.Variants.Values)
            {
                if (variant.Draft is not null)
                {
                    restoreAllowed.Add(variant.Locale);
                }
            }
            foreach (var named in restored.Locales)
            {
                restoreAllowed.Add(named);
            }
            var liveNow = MatchedWrites.LiveUndrafted(ctx, loaded, target, entryChanges ?? []);
            foreach (var added in AddedSince(loaded, undoneRevision, liveNow))
            {
                restoreAllowed.Add(added);
            }
        }

        // Rule a and e: a language that enters the changeset, from its shared draft or its published version,
        // brings every language with a shared draft along only when it starts from a shared draft. The entering
        // drafts are brought in and reconciled as they were before the write; the write comes after.
        var liveFromPublished = target.Changeset is not null && type.HasMatchedList && type.HasVariants
            ? MatchedWrites.LiveUndrafted(ctx, loaded, target, entryChanges ?? [])
            : [];
        if (restoreAllowed is not null)
        {
            liveFromPublished = [.. liveFromPublished.Where(restoreAllowed.Contains)];
        }
        var enteredFromPublished = new HashSet<string>(StringComparer.Ordinal);
        // A language that enters from its shared draft brings every field that draft changes, not only the ones written.
        var enteredFromShared = new HashSet<string>(StringComparer.Ordinal);
        List<string> companions = [];
        long? enteringRevision = null;
        // A published language only receives when it enters, and so does one taken down without changes since. A write that
        // changes nothing in it leaves it out of the changeset. The revision is taken, and the language's edit lease
        // checked, once the write is known to change something: a fork that only receives isn't marked with it.
        var mayStayOut = false;
        MatchedWrites.EnteringPlan? enteringPlan = null;
        var carriedOnlyEntering = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (target.Changeset is not null && type.HasMatchedList && type.HasVariants && locale is not null
            && !ctx.MatchedCarryDisabled
            && touched.Any(p => !p.IsInvariant && p.Locale == locale)
            && loaded.Variant(locale) is { Draft: null } writerPart
            && (writerPart.Published is not null || writerPart.SharedDraft is not null))
        {
            var enteringStep = await MatchedWrites.EnterAsync(ctx, target, loaded, entryChanges ?? [], [locale],
                bringCompanions: restored is null, allowStayOut: true, includeLiveTargets: restored is null,
                revision: null, writerLocale: locale, ct).ConfigureAwait(false);
            loaded = enteringStep.Loaded;
            companions = [.. enteringStep.Companions];
            enteredFromShared.UnionWith(enteringStep.Entering.Where(l => !enteringStep.EnteredFromPublished.Contains(l)));
            mayStayOut = enteringStep.MayStayOut;
            foreach (var paired in enteringStep.CarriedOnly)
            {
                carriedOnlyEntering[paired.Key] = paired.Value;
            }
            if (enteringStep.Entering.Count > 0)
            {
                enteringPlan = enteringStep.Plan;
                enteringRevision = enteringStep.Revision;
            }
            foreach (var entered in enteringStep.EnteredFromPublished.Where(l => l != locale))
            {
                enteredFromPublished.Add(entered);
            }
            foreach (var live in liveFromPublished.Where(l => l != locale && !companions.Contains(l, StringComparer.Ordinal)))
            {
                enteredFromPublished.Add(live);
            }
            touched = TouchedParts(loaded, locale, op);
        }

        var rights = await FieldRights.ForAsync(ctx, loaded, locale, ct).ConfigureAwait(false);
        // What the write is compared with: what its layer shows.
        MatchedWrites.Context? matched = null;
        var current = loaded.CurrentFields(locale);
        IReadOnlyList<string> seeded = [];
        // A variant the write creates, or a never-published one starting again, starts its matched lists with the items
        // another language has and empty texts (rule 10, as entries.addLocale without from does).
        if (type.HasMatchedList && type.HasVariants && locale is not null)
        {
            matched = new MatchedWrites.Context(ctx.Schema, loaded, target, entryChanges, ctx)
            {
                WriterHistory = originalLoaded.Variant(locale),
                PublishedLanguages = enteredFromPublished,
            };
            if (MatchedWrites.StartsFresh(loaded.Variant(locale)))
            {
                var shown = (JsonObject)current.DeepClone();
                matched.SeedNewVariant(locale, current);
                seeded = [.. type.Variant.Fields.Select(f => f.Key).Where(key => !JsonNode.DeepEquals(shown[key], current[key]))];
            }
            // Reading a language that starts again shows its lists empty, so a list given whole says nothing about the items it starts with.
            if (!ctx.MatchedCarryDisabled && originalLoaded.Variant(locale) is { } before && MatchedWrites.StartsFresh(before))
            {
                op = MatchedWrites.KeepUnseenItems(type, op, current);
            }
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
        if (target.Changeset is { } changeset)
        {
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

        if (mayStayOut && enteringPlan is not { Writes.Count: > 0 } && outcome.ChangedFields.All(f => type.Invariant.FindField(f) is not null))
        {
            loaded = working = originalLoaded;
            touched = TouchedParts(loaded, locale, op);
            enteredFromPublished.Clear();
            enteredFromShared.Clear();
            enteringPlan = null;
            enteringRevision = null;
            mayStayOut = false;
        }

        if (outcome.Changes.Count == 0 && companions.Count == 0 && enteringRevision is null)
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

        if (mayStayOut)
        {
            await EditLeases.CheckWriteAsync(ctx, loaded.Entry.Id, locale!, target.Changeset!.Id, ct, outcome.ChangedFields).ConfigureAwait(false);
            enteringRevision = await ctx.Content.NextRevisionAsync(loaded.Entry.Id, ct).ConfigureAwait(false);
        }

        // A write that changes a matched list can bring live languages outside the changeset into it as carried
        // drafts. They enter from their published version, so they first receive the changeset's existing
        // difference, then the write carries its own difference to them as any write does.
        if (target.Changeset is { } liveChangeset && type.HasMatchedList && type.HasVariants && locale is not null
            && !ctx.MatchedCarryDisabled)
        {
            var touchedForLive = TouchedFields(type, op).Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
            var matchedChanged = type.Fields.Any(f => f.IsMatchedList(MatchedContext.Entry) && touchedForLive.Contains(f.Key)
                && MatchedWrites.Changes(ctx.Schema, f, writerBefore[f.Key], outcome.Snapshot[f.Key]));
            if (matchedChanged)
            {
                var live = MatchedWrites.LiveUndrafted(ctx, loaded, target, entryChanges ?? []);
                if (restoreAllowed is not null)
                {
                    live = [.. live.Where(restoreAllowed.Contains)];
                }
                if (live.Count > 0)
                {
                    var liveStep = await MatchedWrites.EnterAsync(ctx, target, loaded, entryChanges ?? [], live,
                        bringCompanions: false, allowStayOut: false, includeLiveTargets: restoreAllowed is null,
                        revision: enteringRevision, writerLocale: locale, ct).ConfigureAwait(false);
                    if (liveStep.Entering.Count > 0)
                    {
                        enteringRevision = liveStep.Revision;
                        foreach (var language in liveStep.Entering)
                        {
                            enteredFromPublished.Add(language);
                        }
                        loaded = liveStep.Loaded;
                        // The carry plan must read the entry after the live languages entered.
                        matched = null;
                        foreach (var paired in liveStep.CarriedOnly)
                        {
                            carriedOnlyEntering[paired.Key] = paired.Value;
                        }
                        enteringPlan = enteringPlan is null ? liveStep.Plan : MergeEnteringPlans(enteringPlan, liveStep.Plan);
                    }
                }
            }
        }

        // What this write carries to the entry's other languages (the fields the patch touched; a changeset's fork may
        // bring other shared-draft fields into its view without this write changing them).
        var carryPlan = MatchedWrites.CarryPlan.None;
        IReadOnlySet<string>? touchedFieldKeys = null;
        if (type.HasMatchedList)
        {
            touchedFieldKeys = TouchedFields(type, op).Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
            var carryContext = matched ?? new MatchedWrites.Context(ctx.Schema, loaded, target, entryChanges, ctx)
            {
                WriterHistory = originalLoaded.Variant(locale),
                PublishedLanguages = enteredFromPublished,
            };
            carryContext.RestoredFields = restored?.Fields;
            carryContext.MissingRestoreVersions = restored?.Missing;
            carryContext.AllowedLocales = restoreAllowed;
            carryContext.UndoneRevision = undoneRevision;
            carryPlan = carryContext.Plan(locale, writerBefore, outcome.Snapshot, touchedFieldKeys);
        }
        if (enteringPlan is not null && enteredFromPublished.Count > 0)
        {
            enteringPlan = new MatchedWrites.EnteringPlan(enteringPlan.Loaded, [.. enteringPlan.Writes.Select(w =>
                enteredFromPublished.Contains(w.Locale) && originalLoaded.Variant(w.Locale) is { } original ? w with { Part = original } : w)]);
        }
        var otherWrites = new Dictionary<string, EnteringOther>(StringComparer.Ordinal);
        if (enteringPlan is not null)
        {
            foreach (var write in enteringPlan.Writes.Where(w => w.Locale != locale))
            {
                var carriedOnly = carriedOnlyEntering.TryGetValue(write.Locale, out var enteredOnly)
                    ? enteredOnly
                    : write.Part.Draft is { ChangedFields.Count: > 0 } ? write.Part.Draft.CarriedOnly : true;
                otherWrites[write.Locale] = new EnteringOther(write.Locale, write.Part, write.Before, write.After,
                    [.. write.ChangedFields], [.. write.LostFields], [.. write.LostItems], carriedOnly);
            }
            foreach (var carry in carryPlan.Locales.Where(c => c.Locale != locale))
            {
                if (otherWrites.TryGetValue(carry.Locale, out var prior))
                {
                    otherWrites[carry.Locale] = prior with
                    {
                        After = carry.After,
                        ChangedFields = [.. prior.ChangedFields.Concat(carry.ChangedFields).Distinct(StringComparer.Ordinal)],
                        LostFields = carry.LostTexts ? [.. prior.LostFields.Concat(carry.ChangedFields).Distinct(StringComparer.Ordinal)] : prior.LostFields,
                    };
                }
                else
                {
                    var part = enteredFromPublished.Contains(carry.Locale) && originalLoaded.Variant(carry.Locale) is { } original
                        ? original
                        : carry.Part;
                    var carriedOnly = part.Draft is { ChangedFields.Count: > 0 } ? part.Draft.CarriedOnly : true;
                    otherWrites[carry.Locale] = new EnteringOther(carry.Locale, part, carry.Before, carry.After,
                        [.. carry.ChangedFields], carry.LostTexts ? [.. carry.ChangedFields] : [], [], carriedOnly);
                }
            }
            // A live language that entered only to receive the carry and ends where it was stays out of the changeset.
            foreach (var language in enteredFromPublished.Where(l => l != locale))
            {
                if (otherWrites.TryGetValue(language, out var other) && originalLoaded.Variant(language) is { } before &&
                    type.Variant.ChangedFields(other.After, before.CurrentFields).Count == 0)
                {
                    otherWrites.Remove(language);
                    loaded = loaded.WithPart(before);
                    working = working.WithPart(before);
                }
            }
            MatchedWrites.WarnLost(ctx, [.. enteringPlan.Writes.Where(w => w.Locale == locale || otherWrites.ContainsKey(w.Locale))]);
        }
        var restoredNotes = new List<WriteWarning>();
        if (restored is not null)
        {
            var updatedCarries = new List<MatchedWrites.LocaleCarry>();
            foreach (var carry in carryPlan.Locales)
            {
                // Without a version nothing is brought back there: it is a carry like any other.
                if (carry.Locale == locale || !restored.Fields.ContainsKey(carry.Locale))
                {
                    updatedCarries.Add(carry);
                    continue;
                }
                otherWrites.TryGetValue(carry.Locale, out var other);
                var finalAfter = other?.After ?? carry.After;
                var changed = (other?.ChangedFields ?? []).Concat(carry.ChangedFields).Distinct(StringComparer.Ordinal).ToList();
                var checkedWrite = await CheckRestoredAsync(ctx, loaded, carry.Locale, finalAfter, changed, restored.Fields, ct).ConfigureAwait(false);
                restoredNotes.AddRange(checkedWrite.Notes);
                var checkedAfter = checkedWrite.Snapshot;
                var checkedFields = changed.Concat(checkedWrite.ChangedFields).Distinct(StringComparer.Ordinal).ToList();
                updatedCarries.Add(carry with { After = checkedAfter, ChangedFields = checkedFields });
                if (other is not null)
                {
                    otherWrites[carry.Locale] = other with { After = checkedAfter, ChangedFields = checkedFields };
                }
            }
            carryPlan = carryPlan with { Locales = updatedCarries };
        }
        var lostLocales = new HashSet<string>(StringComparer.Ordinal);
        foreach (var other in otherWrites.Values)
        {
            if (other.LostFields.Count > 0 || other.LostItems.Count > 0)
            {
                lostLocales.Add(other.Locale);
            }
        }
        foreach (var carry in carryPlan.Locales)
        {
            if (carry.LostTexts)
            {
                lostLocales.Add(carry.Locale);
            }
        }
        if (enteringPlan is not null || otherWrites.Count > 0)
        {
            // The rights and leases of every language this write changes beyond the writer, and of the languages
            // rule 7 checks, are checked before the first part is saved.
            var targetLocales = otherWrites.Keys
                .Concat(carryPlan.CheckedLocales ?? [])
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            await MatchedWrites.RequireRightsAsync(ctx, loaded, targetLocales,
                l => otherWrites.TryGetValue(l, out var other) ? other.ChangedFields : (carryPlan.CheckedFields ?? []), ct).ConfigureAwait(false);
            foreach (var language in otherWrites.Keys.Union(enteredFromShared, StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                IEnumerable<string> fields = language == locale ? outcome.ChangedFields
                    : otherWrites.TryGetValue(language, out var written) ? written.ChangedFields : [];
                if (enteredFromShared.Contains(language))
                {
                    fields = fields.Union(loaded.Variant(language)?.Draft?.ChangedFields ?? [], StringComparer.Ordinal);
                }
                await EditLeases.CheckWriteAsync(ctx, loaded.Entry.Id, language, target.Layer, ct, [.. fields]).ConfigureAwait(false);
            }
        }

        var checkpoints = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var completed = await DraftCompletion.CompleteAsync(ctx, target, loaded.Entry.Id, revision =>
        {
            if (fork is not null)
            {
                // A part this write leaves as the changeset shows it isn't forked: the shared draft's other fields would come with it.
                working = fork(revision, touched.Where(p => outcome.ChangedFields.Any(f => p.Schema.FindField(f) is not null)), kept);
            }
            var writes = new List<DraftCompletion.PartWrite>();
            var enteringWriter = enteringPlan is not null && originalLoaded.Variant(locale) is { Draft: null };
            foreach (var schema in new[] { type.Invariant, type.Variant })
            {
                var fields = outcome.ChangedFields.Where(f => schema.FindField(f) is not null).ToList();
                if (!schema.IsInvariant && fields.Count > 0)
                {
                    // The items the language starts with are a change too: a write from an older revision conflicts with them.
                    fields = [.. fields.Union(seeded, StringComparer.Ordinal)];
                }
                var part = schema.IsInvariant ? working.Invariant : working.Variant(locale);
                var beforeFork = schema.IsInvariant ? originalLoaded.Invariant : originalLoaded.Variant(locale);
                var forkChanged = part is { Draft: not null } && loaded.AllParts.FirstOrDefault(p => p.Locale == part.Locale)?.Draft is null
                    ? schema.ChangedFields(part.CurrentFields, loaded.AllParts.First(p => p.Locale == part.Locale).CurrentFields)
                    : [];
                var viewChanged = fields.Concat(forkChanged).ToList();
                if (schema == type.Variant && enteringWriter)
                {
                    viewChanged = [.. viewChanged.Concat(part?.Draft?.ChangedFields ?? []).Distinct(StringComparer.Ordinal)];
                }
                if (fields.Count == 0 && forkChanged.Count == 0 && !(schema == type.Variant && enteringWriter))
                {
                    continue;
                }

                // Writing a locale the entry has no variant in yet creates the variant.
                if (part is null)
                {
                    var row = new PartRow(loaded.Entry.Id, locale!, null, null, null, 0, [], ctx.Now, ctx.Now) { CreatedRevision = revision };
                    var created = new PartState(schema, row, null, null) { Layer = target.Layer };
                    if (target.Layer is not null)
                    {
                        created = Forking.Fork(ctx, created, null, revision, out _);
                    }
                    writes.Add(carryPlan.WriterCheckpoint(new DraftCompletion.PartWrite(created, outcome.Snapshot, viewChanged, fields)
                    {
                        RowFields = fields,
                        InsertPart = true,
                        VariantCreated = new VariantCreatedPayload(locale!, null),
                        CheckpointPart = beforeFork,
                    }, schema, writerBefore));
                    continue;
                }

                var writerWrite = carryPlan.WriterCheckpoint(new DraftCompletion.PartWrite(part, outcome.Snapshot, viewChanged, fields)
                {
                    RowFields = fields,
                    CheckpointPart = beforeFork,
                }, schema, writerBefore);
                if (enteringPlan is not null && !schema.IsInvariant && enteringPlan.Writes.FirstOrDefault(w => w.Locale == locale) is { } writerPlan)
                {
                    var writerFromShared = originalLoaded.Variant(locale) is { Draft: null, Published: null };
                    if (writerFromShared)
                    {
                        writerWrite = writerWrite with
                        {
                            CheckpointBeforeRemoval = writerWrite.CheckpointBeforeRemoval || writerPlan.LostFields.Count > 0 || writerPlan.LostItems.Count > 0,
                            CheckpointBefore = null,
                            CheckpointPart = writerPlan.Part,
                        };
                    }
                }
                writes.Add(writerWrite);
            }
            foreach (var other in otherWrites.Values.OrderBy(o => o.Locale, StringComparer.Ordinal))
            {
                var otherLocale = other.Locale;
                writes.Add(new DraftCompletion.PartWrite(other.Part, other.After, other.ChangedFields, other.ChangedFields)
                {
                    RowFields = other.ChangedFields,
                    CheckpointBeforeRemoval = other.LostFields.Count > 0 || other.LostItems.Count > 0,
                    CheckpointPart = other.Part,
                    CarriedOnly = other.CarriedOnly,
                    OnCheckpoint = version => checkpoints[otherLocale] = version.Id,
                });
            }
            foreach (var companion in companions.Where(c => !otherWrites.ContainsKey(c)))
            {
                var companionPart = loaded.Variant(companion)!;
                var changed = companionPart.Draft?.ChangedFields ?? [];
                writes.Add(new DraftCompletion.PartWrite(companionPart, companionPart.CurrentFields, changed, changed)
                {
                    RowFields = changed,
                    CarriedOnly = companionPart.Draft?.CarriedOnly ?? true,
                });
            }
            var saveCarry = enteringPlan is not null ? carryPlan with { Locales = [] } : carryPlan;
            return new ValueTask<DraftCompletion.Plan>(new DraftCompletion.Plan(working, working.CurrentParent, writes, saveCarry, DraftLocale: locale)
            {
                ReadPlanChanges = true,
                OnCarryCheckpoint = (otherLocale, version) => checkpoints[otherLocale] = version.Id,
            });
        }, ct, enteringRevision).ConfigureAwait(false);
        var after = completed.Loaded;
        var savedDraft = completed.Draft;
        var otherLocales = completed.OtherLocales.Where(o => o.Locale != locale).ToList();
        foreach (var other in otherWrites.Values)
        {
            if (otherLocales.All(o => o.Locale != other.Locale))
            {
                otherLocales.Add(new OtherLocale(other.Locale, completed.Revision, after.Variant(other.Locale)?.Draft?.ChangedFields ?? []));
            }
        }
        foreach (var companion in companions)
        {
            if (otherLocales.All(o => o.Locale != companion))
            {
                otherLocales.Add(new OtherLocale(companion, completed.Revision, after.Variant(companion)?.Draft?.ChangedFields ?? []));
            }
        }
        otherLocales = [.. otherLocales.DistinctBy(o => o.Locale).OrderBy(o => o.Locale, StringComparer.Ordinal)];
        var restoreTexts = RestoreTextsFor(otherLocales, locale, lostLocales, checkpoints, originalLoaded);
        return new EntryWriteResult
        {
            Entry = await EntryLoader.BuildViewAsync(ctx, after, locale, ct, savedDraft?.Conflicts).ConfigureAwait(false),
            Target = target.ToResult(),
            Draft = savedDraft,
            Changes = outcome.Changes,
            OtherLocales = otherLocales,
            Warnings = [.. await EntryLoader.WarningsAsync(ctx, type, kept is null ? outcome.Snapshot : after.CurrentFields(locale), ct).ConfigureAwait(false), .. outcome.Notes, .. InvariantOnly(type, op), .. restoredNotes],
            Links = new WriteLinks(null, null, null),
            Undo = Undo(loaded.Entry.Id, locale, current, outcome, completed.Revision, target, rights, restoreTexts,
                type.HasVariants && outcome.ChangedFields.Any(f => type.FindField(f)?.IsMatchedList(MatchedContext.Entry) == true)),
            Unchanged = false,
            DryRun = ctx.DryRun,
        };
    }

    /// <summary>
    /// Brings the languages components.extract or components.inline changes into the changeset, before the components are
    /// read: a published language is forked from its published version, a shared-only one from its shared draft, and
    /// reconciliation gives them the changeset's existing item differences, which may move or remove the component.
    /// </summary>
    internal static async ValueTask<MatchedWrites.EnteringStep> EnterLocalesAsync(OperationContext ctx, ResolvedTarget target, LoadedEntry loaded,
        string writerLocale, IReadOnlyCollection<string> locales, IReadOnlyList<ChangeRow>? changes, CancellationToken ct)
    {
        var type = loaded.Type;
        if (target.Changeset is null || !type.HasMatchedList || !type.HasVariants || ctx.MatchedCarryDisabled)
        {
            return MatchedWrites.EnteringStep.None(loaded);
        }
        var toEnter = locales.Where(l => l == writerLocale)
            .Concat(locales.Where(l => l != writerLocale).Order(StringComparer.Ordinal)).ToList();
        return await MatchedWrites.EnterAsync(ctx, target, loaded, changes ?? [], toEnter,
            bringCompanions: false, allowStayOut: false, includeLiveTargets: false,
            revision: loaded.Entry.Revision + 1, writerLocale: writerLocale, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes a set of top-level fields into several languages of one entry as one write through
    /// <see cref="DraftCompletion.CompleteAsync"/>: one revision for every part, each locale's own part saved with its
    /// own rights, lease, draft event and projection (components.extract and components.inline on a matched list do the
    /// same thing in every language). The result's <c>otherLocales</c> names each language written besides the one asked for.
    /// </summary>
    internal static async ValueTask<EntryWriteResult> ApplyLocalesAsync(OperationContext ctx, ResolvedTarget target, MatchedWrites.EnteringStep enteringStep, string writerLocale,
        IReadOnlyDictionary<string, JsonObject> sets, IReadOnlyDictionary<string, JsonObject>? storedByLocale, CancellationToken ct)
    {
        var loaded = enteringStep.Loaded;
        var originalLoaded = enteringStep.Original;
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

        var targetChanges = target.Changeset is { } changesetLayer
            ? (entryChanges ?? []).Where(c => c.ChangesetId == changesetLayer.Id).ToList()
            : [];
        var entering = enteringStep.Entering;
        var enteringPlan = entering.Count > 0 ? enteringStep.Plan : null;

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
                Forking.EnsureNotTakenDown(part, targetChanges);
            }
            var current = loaded.WriterFields(locale);
            if (type.HasMatchedList && type.HasVariants && MatchedWrites.StartsFresh(part))
            {
                new MatchedWrites.Context(ctx.Schema, loaded, target, entryChanges, ctx).SeedNewVariant(locale, current);
            }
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

        bool CarriedOnlyFor(string locale)
        {
            if (locale == writerLocale)
            {
                return false;
            }
            if (enteringStep.CarriedOnly.TryGetValue(locale, out var value))
            {
                return value;
            }
            return originalLoaded.Variant(locale)?.Draft is { ChangedFields.Count: > 0 } draft && draft.CarriedOnly;
        }
        var combined = new Dictionary<string, LocaleWrite>(StringComparer.Ordinal);
        if (enteringPlan is not null)
        {
            MatchedWrites.WarnLost(ctx, enteringPlan.Writes);
            foreach (var write in enteringPlan.Writes)
            {
                combined[write.Locale] = new LocaleWrite(loaded.Variant(write.Locale)!, write.Part, write.After,
                    [.. write.ChangedFields], [.. write.LostFields], [.. write.LostItems], CarriedOnlyFor(write.Locale));
            }
        }
        foreach (var plan in plans)
        {
            if (combined.TryGetValue(plan.Locale, out var prior))
            {
                combined[plan.Locale] = prior with
                {
                    After = plan.Outcome.Snapshot,
                    ChangedFields = [.. prior.ChangedFields.Concat(plan.Outcome.ChangedFields).Distinct(StringComparer.Ordinal)],
                    CarriedOnly = CarriedOnlyFor(plan.Locale),
                };
            }
            else
            {
                combined[plan.Locale] = new LocaleWrite(plan.Part, plan.Part, plan.Outcome.Snapshot,
                    [.. plan.Outcome.ChangedFields], [], [], CarriedOnlyFor(plan.Locale));
            }
        }
        foreach (var locale in entering.Where(l => !combined.ContainsKey(l)))
        {
            if (loaded.Variant(locale) is not { Draft: { } draft } part || draft.ChangedFields.Count == 0)
            {
                continue;
            }
            combined[locale] = new LocaleWrite(part, originalLoaded.Variant(locale) ?? part, part.CurrentFields,
                [.. draft.ChangedFields], [], [], CarriedOnlyFor(locale));
        }
        var writeOrder = new List<string>();
        foreach (var plan in plans)
        {
            if (!writeOrder.Contains(plan.Locale, StringComparer.Ordinal))
            {
                writeOrder.Add(plan.Locale);
            }
        }
        if (enteringPlan is not null)
        {
            foreach (var write in enteringPlan.Writes)
            {
                if (!writeOrder.Contains(write.Locale, StringComparer.Ordinal))
                {
                    writeOrder.Add(write.Locale);
                }
            }
        }
        foreach (var locale in combined.Keys.Order(StringComparer.Ordinal))
        {
            if (!writeOrder.Contains(locale, StringComparer.Ordinal))
            {
                writeOrder.Add(locale);
            }
        }
        // A published language that received nothing and was not changed by the write stays out.
        loaded = MatchedWrites.LeaveOut(loaded, enteringStep, writeOrder.ToHashSet(StringComparer.Ordinal));
        if (writeOrder.Count == 0)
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

        // A grant limited to some languages changes all of them or none: refused whole, naming every language it leaves out.
        if (!EntryLimits.Unlimited(ctx))
        {
            var refused = new List<string>();
            foreach (var locale in writeOrder)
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
        if (target.Changeset is not null)
        {
            var otherFields = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            void AddFields(string locale, IEnumerable<string> fields)
            {
                if (!otherFields.TryGetValue(locale, out var list))
                {
                    otherFields[locale] = list = [];
                }
                list.AddRange(fields);
            }
            foreach (var write in enteringPlan?.Writes ?? [])
            {
                AddFields(write.Locale, write.ChangedFields);
            }
            foreach (var (locale, plan) in combined)
            {
                if (plans.All(p => p.Locale != locale))
                {
                    AddFields(locale, plan.ChangedFields);
                }
            }
            if (otherFields.Count > 0)
            {
                await MatchedWrites.RequireRightsAsync(ctx, loaded, [.. otherFields.Keys.Order(StringComparer.Ordinal)],
                    l => otherFields[l], ct).ConfigureAwait(false);
            }
        }

        // The leases of every language written, with the fields that change there; one entering from its shared draft
        // brings every field that draft changes. A language left out is not checked.
        foreach (var locale in writeOrder.Order(StringComparer.Ordinal))
        {
            IEnumerable<string> fields = combined[locale].ChangedFields;
            if (entering.Contains(locale, StringComparer.Ordinal) && !enteringStep.EnteredFromPublished.Contains(locale))
            {
                fields = fields.Union(loaded.Variant(locale)?.Draft?.ChangedFields ?? [], StringComparer.Ordinal);
            }
            await EditLeases.CheckWriteAsync(ctx, entryId, locale, target.Layer, ct, [.. fields]).ConfigureAwait(false);
        }

        var checkpoints = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var completed = await DraftCompletion.CompleteAsync(ctx, target, entryId, revision =>
        {
            var writes = new List<DraftCompletion.PartWrite>();
            foreach (var locale in writeOrder)
            {
                var plan = combined[locale];
                var part = plan.Part;
                if (target.Layer is not null && part.Draft is null)
                {
                    part = Forking.Fork(ctx, part, null, revision, out _);
                }
                var carriedOnly = plan.CarriedOnly ?? (part.Draft is { ChangedFields.Count: > 0 } ? part.Draft.CarriedOnly : true);
                var atLocale = locale;
                var matchedChanged = plan.ChangedFields.Any(f => type.FindField(f) is { } field && field.IsMatchedList(MatchedContext.Entry));
                writes.Add(new DraftCompletion.PartWrite(part, plan.After, plan.ChangedFields, plan.ChangedFields)
                {
                    RowFields = plan.ChangedFields,
                    CheckpointBeforeRemoval = plan.LostFields.Count > 0 || plan.LostItems.Count > 0 || (atLocale != writerLocale && matchedChanged),
                    CheckpointPart = plan.CheckpointPart,
                    CarriedOnly = carriedOnly,
                    OnCheckpoint = version => checkpoints[atLocale] = version.Id,
                });
            }
            return new ValueTask<DraftCompletion.Plan>(new DraftCompletion.Plan(loaded, loaded.CurrentParent, writes, DraftLocale: writerLocale));
        }, ct).ConfigureAwait(false);
        var after = completed.Loaded;
        var otherLocales = writeOrder.Where(l => l != writerLocale).Order(StringComparer.Ordinal)
            .Select(l => new OtherLocale(l, completed.Revision, after.Variant(l)?.Draft?.ChangedFields ?? []))
            .ToList();
        var lostLocales = otherLocales.Select(o => o.Locale).ToHashSet(StringComparer.Ordinal);
        var restoreTexts = RestoreTextsFor(otherLocales, writerLocale, lostLocales, checkpoints, originalLoaded);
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
                ? Undo(entryId, writerLocale, writerBefore, writerOutcome, completed.Revision, target, writerRights, restoreTexts)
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

    /// <summary>The texts entries.update can bring back from versions, by locale, the languages it named, and the write's revision when the versions hold it.</summary>
    private sealed record RestoredTexts(IReadOnlyDictionary<string, JsonObject> Fields, IReadOnlySet<string> Locales, IReadOnlySet<string> Missing, long? Revision);

    /// <summary>
    /// Reads the versions named by <see cref="UpdateEntry.RestoreTexts"/> as entries.restoreVersion does: each must
    /// belong to the entry and that language and be one the actor may see. A version that is gone leaves its language
    /// without texts, said by a warning when it comes to bringing them back.
    /// </summary>
    private static async ValueTask<RestoredTexts?> ReadRestoreTextsAsync(OperationContext ctx, LoadedEntry loaded, string? writerLocale,
        IReadOnlyDictionary<string, Guid?>? restoreTexts, CancellationToken ct)
    {
        if (restoreTexts is null)
        {
            return null;
        }
        var type = loaded.Type;
        if (!type.HasMatchedList || !type.HasVariants || writerLocale is null)
        {
            throw Fail.Usage(UsageReason.BadInput, "'restoreTexts' needs an entry type with a matched list and languages.",
                "Leave 'restoreTexts' out for types without a matched list.");
        }
        var fields = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var named = new HashSet<string>(StringComparer.Ordinal);
        var missing = new HashSet<string>(StringComparer.Ordinal);
        long? revision = null;
        foreach (var (locale, versionId) in restoreTexts.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            EntryLoader.CheckLocale(ctx.Schema, loaded.Entry.SiteId, locale);
            if (locale == writerLocale)
            {
                throw Fail.Usage(UsageReason.BadInput, $"'restoreTexts' names '{locale}', the language this write changes.",
                    "Name the entry's other languages in 'restoreTexts'.",
                    [new ProblemError("/restoreTexts/" + locale, "badInput", "the language written")]);
            }
            named.Add(locale);
            if (versionId is not { } id)
            {
                continue;
            }
            var row = (await ctx.Content.GetVersionsAsync([id], ct).ConfigureAwait(false)).FirstOrDefault();
            if (row is null)
            {
                missing.Add(locale);
                continue;
            }
            if (row.EntryId != loaded.Entry.Id ||
                (row.Kind != VersionRow.Published && row.ChangesetId is { } changeset &&
                 !await ChangesetAccess.SeesAsync(ctx, changeset, ct).ConfigureAwait(false)))
            {
                // Not this entry's or not visible: answered exactly as a version that is gone.
                missing.Add(locale);
                continue;
            }
            if (row.Locale == PartRow.Invariant || row.Locale != locale)
            {
                throw Fail.Usage(UsageReason.BadInput, $"The version '{id}' is of '{row.Locale}', not '{locale}'.",
                    "Name a version of that language in 'restoreTexts', or leave it out.",
                    [new ProblemError("/restoreTexts/" + locale, "badInput", "a version of this language")]);
            }
            fields[locale] = Checkpoints.ReadFields(ctx, type, row, defaults: false);
            if (row.WriteRevision is { } written)
            {
                revision = revision is { } prior ? Math.Max(prior, written) : written;
            }
        }
        return new RestoredTexts(fields, named, missing, revision);
    }

    /// <summary>
    /// The revision of the write an undo undoes: the restored versions' write revision, else the revision at which the
    /// restored languages' drafts were changed for the fields the undo writes, else null (the caller uses baseRevision).
    /// </summary>
    private static long? UndoneRevision(LoadedEntry loaded, RestoredTexts? restored, ContentTypeSchema type, UpdateEntry op)
    {
        if (restored is null)
        {
            return null;
        }
        if (restored.Revision is { } revision)
        {
            return revision;
        }
        var fields = TouchedFields(type, op).Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
        long? fromDrafts = null;
        foreach (var named in restored.Locales)
        {
            if (loaded.Variant(named)?.Draft?.FieldRevisions is not { } revisions)
            {
                continue;
            }
            foreach (var (field, value) in revisions)
            {
                if ((fields.Count == 0 || fields.Contains(field)) && value is JsonValue json &&
                    json.GetValueKind() == System.Text.Json.JsonValueKind.Number && (long)FieldValues.AsDouble(json) is > 0 and var at)
                {
                    fromDrafts = fromDrafts is { } prior ? Math.Max(prior, at) : at;
                }
            }
        }
        return fromDrafts;
    }

    /// <summary>The languages the entry has now that it didn't have at <paramref name="revision"/>: their variants were created after that write.</summary>
    private static HashSet<string> AddedSince(LoadedEntry loaded, long? revision, IEnumerable<string> locales)
    {
        var added = new HashSet<string>(StringComparer.Ordinal);
        if (revision is not { } since)
        {
            return added;
        }
        foreach (var locale in locales)
        {
            if (loaded.Variant(locale) is { Part.CreatedRevision: var created } && created > since)
            {
                added.Add(locale);
            }
        }
        return added;
    }

    /// <summary>
    /// Checks and prepares the other language's carried values as an ordinary write of that language does: field
    /// permissions, retired and unknown fields, references and validation. Only nodes the undo brings back or changes
    /// are written and checked; items and objects that stay keep their stored values. Added texts come from
    /// <paramref name="restoredFields"/> (the version's fields), as entries.restoreVersion writes a version.
    /// </summary>
    private static async ValueTask<PatchOutcome> CheckRestoredAsync(OperationContext ctx, LoadedEntry loaded, string locale, JsonObject after,
        IReadOnlyList<string> changedFields, IReadOnlyDictionary<string, JsonObject> restoredFields, CancellationToken ct)
    {
        var type = loaded.Type;
        var current = loaded.CurrentFields(locale);
        var rights = await FieldRights.ForAsync(ctx, loaded, locale, ct).ConfigureAwait(false);
        var changes = FieldChanges.Between(type, current, after, changedFields);
        var set = new JsonObject();
        var validation = (JsonObject)after.DeepClone();
        foreach (var change in changes)
        {
            if (change.Path.EndsWith(FieldChanges.OrderSuffix, StringComparison.Ordinal))
            {
                continue;
            }
            set[change.Path] = change.After?.DeepClone();
            // A path the entry already has is reset to its stored value (so only the change is judged); a list item
            // the undo brings back stays in place as a placeholder of its key and type.
            if (Drafts.TryReadPath(type, current, change.Path, out var was))
            {
                Drafts.SetPath(type, validation, change.Path, was);
            }
            else
            {
                Drafts.SetPath(type, validation, change.Path, Placeholder(change.After));
            }
        }
        PatchOutcome outcome;
        try
        {
            outcome = await EntryWrites.PatchAsync(ctx, loaded, validation, set, null, rights, ct,
                stored: restoredFields.TryGetValue(locale, out var fields) ? fields : null, heads: ctx.PlanEntries?.Heads).ConfigureAwait(false);
        }
        catch (ProblemException ex)
        {
            throw NamedForLocale(ex, locale);
        }
        var checkedAfter = (JsonObject)after.DeepClone();
        foreach (var change in changes)
        {
            if (change.Path.EndsWith(FieldChanges.OrderSuffix, StringComparison.Ordinal))
            {
                continue;
            }
            if (Drafts.TryReadPath(type, outcome.Snapshot, change.Path, out var normalized))
            {
                Drafts.SetPath(type, checkedAfter, change.Path, normalized);
            }
        }
        return outcome with { Snapshot = checkedAfter };
    }

    /// <summary>A came-back item as its placeholder: its key and type, with no fields yet.</summary>
    private static JsonObject Placeholder(JsonNode? node)
    {
        var placeholder = new JsonObject();
        if (node is JsonObject item)
        {
            foreach (var key in new[] { "key", "type", "componentType" })
            {
                if (item.TryGetPropertyValue(key, out var value))
                {
                    placeholder[key] = value?.DeepClone();
                }
            }
        }
        placeholder["fields"] = new JsonObject();
        return placeholder;
    }

    /// <summary>Names the language another language's restored write refused, keeping its code, reason and errors.</summary>
    private static ProblemException NamedForLocale(ProblemException ex, string locale) =>
        new(ex.Problem with
        {
            Detail = $"In '{locale}': {ex.Problem.Detail ?? ex.Problem.Title}",
            Errors = [.. ex.Problem.Errors.Select(e => e.Locale is null ? e with { Locale = locale } : e)],
        })
        {
            Entry = ex.Entry,
            RunAgain = ex.RunAgain,
            RoutesOf = ex.RoutesOf,
            ReservedRoute = ex.ReservedRoute,
        };

    /// <summary>
    /// The restoreTexts input a result's undo sends: one entry for every other language the write changed, with the
    /// checkpoint (or the published version) holding its texts when texts were lost, else null.
    /// </summary>
    private static Dictionary<string, Guid?> RestoreTextsFor(IReadOnlyList<OtherLocale> otherLocales, string? locale,
        IReadOnlySet<string> lostLocales, IReadOnlyDictionary<string, Guid> checkpoints, LoadedEntry originalLoaded)
    {
        var restoreTexts = new Dictionary<string, Guid?>(StringComparer.Ordinal);
        foreach (var other in otherLocales)
        {
            if (other.Locale == locale)
            {
                continue;
            }
            if (checkpoints.TryGetValue(other.Locale, out var checkpoint))
            {
                restoreTexts[other.Locale] = checkpoint;
            }
            else if (lostLocales.Contains(other.Locale))
            {
                var source = originalLoaded.Variant(other.Locale);
                restoreTexts[other.Locale] = source?.Base?.Id;
            }
            else
            {
                restoreTexts[other.Locale] = null;
            }
        }
        return restoreTexts;
    }

    /// <summary>
    /// An update that sets the changed top-level fields back to what they were, but for what the actor can't change and the
    /// write took from the shared draft: the undo leaves that out, so it stays. Null when there is nothing else to put back.
    /// <paramref name="restoreTexts"/> names what the other languages the write changed bring back from versions.
    /// </summary>
    private static UndoCall? Undo(Guid entryId, string? locale, JsonObject before, PatchOutcome outcome, long revision, ResolvedTarget target, FieldRights rights,
        IReadOnlyDictionary<string, Guid?>? restoreTexts = null, bool matchedChanged = false)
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
        // In a changeset an empty map says that no other language changed, so the undo brings none in.
        if (restoreTexts is { Count: > 0 } || (restoreTexts is not null && target.Changeset is not null && matchedChanged))
        {
            var texts = new JsonObject();
            foreach (var (otherLocale, version) in restoreTexts.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                if (otherLocale == locale)
                {
                    continue;
                }
                texts[otherLocale] = version is { } id ? id.ToString() : null;
            }
            input["restoreTexts"] = texts;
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

    private static MatchedWrites.EnteringPlan MergeEnteringPlans(MatchedWrites.EnteringPlan first, MatchedWrites.EnteringPlan second)
    {
        var writes = first.Writes.ToDictionary(w => w.Locale, StringComparer.Ordinal);
        foreach (var write in second.Writes)
        {
            if (writes.TryGetValue(write.Locale, out var prior))
            {
                var merged = new MatchedWrites.ReconcileWrite(write.Locale, prior.Part, prior.Before, write.After,
                    [.. prior.ChangedFields.Concat(write.ChangedFields).Distinct(StringComparer.Ordinal)],
                    [.. prior.LostFields.Concat(write.LostFields).Distinct(StringComparer.Ordinal)]);
                merged.LostItems.AddRange(prior.LostItems.Concat(write.LostItems).Distinct());
                writes[write.Locale] = merged;
            }
            else
            {
                writes[write.Locale] = write;
            }
        }
        return new MatchedWrites.EnteringPlan(second.Loaded, [.. writes.Values]);
    }

    private sealed record LocaleWrite(PartState Part, PartState CheckpointPart, JsonObject After,
        List<string> ChangedFields, List<string> LostFields, List<(string Field, string Item)> LostItems, bool? CarriedOnly);

    private sealed record EnteringOther(string Locale, PartState Part, JsonObject Before, JsonObject After,
        List<string> ChangedFields, List<string> LostFields, List<(string Field, string Item)> LostItems, bool CarriedOnly);
}
