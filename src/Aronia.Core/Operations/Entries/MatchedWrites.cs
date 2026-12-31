using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// Matched-list writes (docs/spec/03-content-model.md#components): the one module callers use to seed a new variant's
/// matched lists, plan carrying a list's change to the entry's other languages, checkpoint texts that a removal or
/// replacement loses, and save each changed other language through <see cref="EntryWrites.SaveDraftAsync"/> with the
/// operation's one revision, its lease, grant and field checks. The pure diff and key rules are <see cref="MatchedLists"/>.
/// </summary>
internal static class MatchedWrites
{
    /// <summary>
    /// One matched-list write path's context: the schema, the entry it loaded, where it writes and the entry's changes
    /// the caller already has. Seeding a new variant starts each matched list from the language another language has,
    /// and planning compares the written language with its other languages; neither reads storage again.
    /// </summary>
    internal sealed class Context
    {
        public Context(ContentSchema schema, LoadedEntry loaded, ResolvedTarget target, IReadOnlyList<ChangeRow>? changes,
            OperationContext? operation = null)
        {
            Schema = schema;
            Loaded = loaded;
            Target = target;
            Changes = changes;
            Operation = operation;
        }

        public ContentSchema Schema { get; }

        public LoadedEntry Loaded { get; }

        public ResolvedTarget Target { get; }

        public IReadOnlyList<ChangeRow>? Changes { get; }

        private OperationContext? Operation { get; }

        private ContentTypeSchema Type => Loaded.Type;

        /// <summary>
        /// A new variant starts each matched list from the entry's default language (or the first language it has) with
        /// every per-language field empty, keeping keys, types, shared references and invariant item fields. Fields the
        /// write gives in <paramref name="skipFields"/> stay as it gives them.
        /// </summary>
        public void SeedNewVariant(string locale, JsonObject fields, JsonObject? skipFields = null)
        {
            if (!Type.HasMatchedList || !Type.HasVariants)
            {
                return;
            }
            if (MatchedWrites.SourceLocale(Schema, Loaded, Type, Target, Changes, locale) is not { } sourceLocale || Loaded.Variant(sourceLocale) is not { } sourcePart)
            {
                return;
            }
            var sourceFields = sourcePart.CurrentFields;
            foreach (var field in Type.Fields)
            {
                if (!field.IsMatchedList(MatchedContext.Entry) || skipFields?.ContainsKey(field.Key) == true)
                {
                    continue;
                }
                fields[field.Key] = MatchedLists.EmptyCopy(Schema, field, MatchedContext.Entry, sourceFields[field.Key] as JsonArray);
            }
        }

        /// <summary>
        /// Works out what carrying does to the entry's other languages: only for a type with a matched list, and only the
        /// languages the layer written has (a changeset forks a published language, skips one it takes down, and skips one
        /// that exists only in the shared drafts). <paramref name="onlyFields"/> limits the fields to those the write named.
        /// </summary>
        public CarryPlan Plan(string? writerLocale, JsonObject writerBefore, JsonObject writerAfter, IReadOnlyCollection<string>? onlyFields)
        {
            if (!Type.HasMatchedList || writerLocale is null || !Type.HasVariants || Operation?.MatchedCarryDisabled == true)
            {
                return CarryPlan.None;
            }
            var fields = Type.Fields.Where(f => f.IsMatchedList(MatchedContext.Entry) && (onlyFields is null || onlyFields.Contains(f.Key))).ToList();
            if (fields.Count == 0)
            {
                return CarryPlan.None;
            }
            var writerLost = false;
            var locales = new List<LocaleCarry>();

            // A patch that changes no item and no invariant value carries nothing: probe into the language written itself.
            // The probe also finds texts lost in that language, even with no other language to carry to.
            var carries = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var field in fields)
            {
                var before = writerBefore[field.Key] as JsonArray ?? [];
                var probe = MatchedLists.Carry(Schema, field, MatchedContext.Entry, before, writerAfter[field.Key] as JsonArray ?? [], before);
                if (probe.WriterLostTexts)
                {
                    Operation?.Warn(new WriteWarning("textsLost", "/fields/" + field.Key,
                        $"Changing the matched list '{field.Key}' in '{writerLocale}' removed or replaced texts that had been written there; they are kept in {Where(Loaded.Variant(writerLocale))}."));
                }
                writerLost |= probe.WriterLostTexts;
                carries[field.Key] = probe.Changed;
            }
            foreach (var locale in MatchedWrites.AvailableLocales(Loaded, Target, Changes, writerLocale))
            {
                var part = Loaded.Variant(locale)!;
                var before = Loaded.CurrentFields(locale);
                var after = (JsonObject)before.DeepClone();
                var changed = new List<string>();
                var lost = false;
                foreach (var field in fields)
                {
                    if (!carries[field.Key])
                    {
                        continue;
                    }
                    var carried = MatchedLists.Carry(Schema, field, MatchedContext.Entry,
                        writerBefore[field.Key] as JsonArray, writerAfter[field.Key] as JsonArray, before[field.Key] as JsonArray);
                    writerLost |= carried.WriterLostTexts;
                    if (!carried.Changed)
                    {
                        continue;
                    }
                    after[field.Key] = carried.List;
                    changed.Add(field.Key);
                    if (carried.OtherLostTexts)
                    {
                        Operation?.Warn(new WriteWarning("textsLost", "/fields/" + field.Key,
                            $"Carrying the matched list '{field.Key}' into '{locale}' removed or replaced texts that had been written there; they are kept in {Where(part)}."));
                    }
                    lost |= carried.OtherLostTexts;
                }
                if (changed.Count > 0)
                {
                    locales.Add(new LocaleCarry(locale, part, before, after, changed, lost));
                }
            }
            var changedFields = fields.Where(f => carries[f.Key]).Select(f => f.Key).ToList();
            IReadOnlyList<string>? checkedLocales = null;
            if (Target.Layer is not null && changedFields.Count > 0)
            {
                // Rule 7: changing items or an invariant value in a changeset needs the right to change every
                // language the entry has, also one that exists only in the shared drafts.
                checkedLocales = [.. Loaded.Variants.Values
                    .Where(p => p.Locale != writerLocale)
                    .Select(p => p.Locale)
                    .Order(StringComparer.Ordinal)];
            }
            return new CarryPlan(locales, writerLost, null, checkedLocales, changedFields);
        }

        /// <summary>The languages a layer has and the changeset doesn't take down: what carrying and a new language's source choose from.</summary>
        public List<string> AvailableLocales(string? excluding = null) => MatchedWrites.AvailableLocales(Loaded, Target, Changes, excluding);

        /// <summary>The language a new language without <c>from</c> starts its matched items from.</summary>
        public string? SourceLocale(string? excluding = null) => MatchedWrites.SourceLocale(Schema, Loaded, Type, Target, Changes, excluding);
    }

    /// <summary>One other language whose draft changes because a matched list changed in the language written.</summary>
    internal sealed record LocaleCarry(
        string Locale,
        PartState Part,
        JsonObject Before,
        JsonObject After,
        IReadOnlyList<string> ChangedFields,
        bool LostTexts);

    /// <summary>What carrying changes in the other languages, before any part is saved, and whether the write loses texts in writing language.</summary>
    internal sealed record CarryPlan(IReadOnlyList<LocaleCarry> Locales, bool WriterLostTexts, IReadOnlyList<string>? Entered = null,
        IReadOnlyList<string>? CheckedLocales = null, IReadOnlyList<string>? CheckedFields = null)
    {
        public static CarryPlan None { get; } = new([], false);

        /// <summary>True when saving the plan writes, reconciles or checks rights for at least one language.</summary>
        public bool HasWork => Locales.Count > 0 || Entered is { Count: > 0 } || CheckedLocales is { Count: > 0 };

        /// <summary>Sets a part write's checkpoint when removing or replacing items lost texts in the writing language's variant.</summary>
        public DraftCompletion.PartWrite WriterCheckpoint(DraftCompletion.PartWrite write, PartSchema schema, JsonObject writerBefore) =>
            write with { CheckpointBeforeRemoval = WriterLostTexts && !schema.IsInvariant, CheckpointBefore = writerBefore };

        /// <summary>
        /// Saves each changed other language in the write's layer with the operation's one revision: forking a published
        /// language into a changeset from its published version, bumping the part row in the shared draft, checking field
        /// rules and rights, saving the draft (with a checkpoint before texts are removed), and emitting its own
        /// <c>entry.draftSaved</c>. The caller projects the layer once with the returned entry.
        /// </summary>
        public ValueTask<(LoadedEntry Loaded, IReadOnlyList<OtherLocale> OtherLocales)> SaveAsync(
            OperationContext ctx, LoadedEntry after, ResolvedTarget target, long revision, Guid? parentId, CancellationToken ct) =>
            MatchedWrites.SaveAsync(ctx, after, target, this, revision, parentId, ct);
    }

    private static async ValueTask<(LoadedEntry Loaded, IReadOnlyList<OtherLocale> OtherLocales)> SaveAsync(
        OperationContext ctx, LoadedEntry after, ResolvedTarget target, CarryPlan plan, long revision, Guid? parentId, CancellationToken ct)
    {
        if (!plan.HasWork)
        {
            return (after, []);
        }
        var type = after.Type;
        var result = new List<OtherLocale>();
        var guardedLocales = plan.Locales.Select(c => c.Locale)
            .Concat(plan.CheckedLocales ?? [])
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        var guardedFields = plan.CheckedFields is { Count: > 0 }
            ? plan.CheckedFields
            : [.. plan.Locales.SelectMany(c => c.ChangedFields).Distinct(StringComparer.Ordinal)];
        // A grant limited to some languages can edit texts, but a change that alters other languages needs the right to
        // change all of them. Refused whole, naming every language it may not change, before any part is written.
        if (!EntryLimits.Unlimited(ctx))
        {
            var refused = new List<string>();
            foreach (var locale in guardedLocales)
            {
                if (await CheckLocaleAsync(ctx, after, locale, ctx.LimitPermissions, ct).ConfigureAwait(false) is { } refusal)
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
                RefuseForLocales(ctx, after, refused, guardedFields, Access.Permissions.ContentWrite);
            }
        }
        var denied = new List<(string Locale, string Field, string Permission)>();
        foreach (var locale in guardedLocales)
        {
            var rights = await FieldRights.ForAsync(ctx, after, locale, ct).ConfigureAwait(false);
            foreach (var fieldKey in guardedFields)
            {
                if (type.FindField(fieldKey) is { } field && !EntryWrites.ReadOnly(field) && !rights.CanWrite(field, localized: true))
                {
                    denied.Add((locale, fieldKey, field.MissingPermission(ctx.Actor) ?? field.RequiredPermissions.FirstOrDefault() ?? Access.Permissions.ContentWrite));
                }
            }
        }
        if (denied.Count > 0)
        {
            RefuseForLocales(ctx, after, [.. denied.Select(d => d.Locale).Distinct().Order(StringComparer.Ordinal)],
                [.. denied.Select(d => d.Field).Distinct(StringComparer.Ordinal)], denied[0].Permission);
        }
        foreach (var carry in plan.Locales)
        {
            if (ComponentKeys.FindDuplicate(ctx.Schema, type.Variant, carry.After) is { } duplicate)
            {
                throw Fail.Validation(ValidationReason.FieldInvalid, "A field value is invalid",
                    $"Carrying the matched list into '{carry.Locale}' would use the key '{duplicate.Key}' more than once in that language's draft.",
                    "Give the item another key, or remove the item in that language that holds it.",
                    [new ProblemError(duplicate.Pointer, "fieldInvalid", $"The key '{duplicate.Key}' is already used in '{carry.Locale}'")]);
            }
        }
        foreach (var carry in plan.Locales)
        {
            EntryWrites.CheckFieldWrites(ctx, type, carry.Before, carry.After, carry.ChangedFields);
            var part = carry.Part;
            var checkpointPart = part;
            // A new draft made only by this carry is carried-only, as is an empty draft of an unpublished
            // language that now holds only the carry; one someone wrote keeps its own state.
            var carriedOnly = part.Draft is { ChangedFields.Count: > 0 } ? part.Draft.CarriedOnly : true;
            if (target.Layer is not null && part.Draft is null)
            {
                // A published language comes into the changeset from its published version.
                part = Forking.Fork(ctx, part, Forking.FromPublished, revision, out _);
            }
            var saved = await DraftCompletion.SavePartAsync(ctx, target, parentId, revision, new DraftCompletion.PartWrite(
                part, carry.After, carry.ChangedFields, carry.ChangedFields)
            {
                RowFields = carry.ChangedFields,
                CheckpointBeforeRemoval = carry.LostTexts,
                CheckpointPart = checkpointPart,
                CarriedOnly = carriedOnly,
            }, ct).ConfigureAwait(false);
            after = after.WithPart(saved);
            result.Add(new OtherLocale(carry.Locale, revision, saved.Draft?.ChangedFields ?? []));
        }
        if (plan.Entered is { Count: > 0 } entered && target.Layer is not null)
        {
            after = await AlignEnteringTargetsAsync(ctx, target, after, entered, revision, parentId, ct).ConfigureAwait(false);
        }
        return (after, result);
    }

    /// <summary>
    /// Aligns drafts that entered a changeset with what the changeset's other drafts have, keeping each entering
    /// draft's own texts and items. Its own difference already carried to the other languages as an ordinary write.
    /// </summary>
    private static async ValueTask<LoadedEntry> AlignEnteringTargetsAsync(OperationContext ctx, ResolvedTarget target, LoadedEntry loaded,
        IReadOnlyList<string> locales, long revision, Guid? parentId, CancellationToken ct)
    {
        var type = loaded.Type;
        if (!type.HasMatchedList || !type.HasVariants)
        {
            return loaded;
        }
        var entering = locales.Where(l => l != PartRow.Invariant && loaded.Variant(l)?.Draft is not null)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        if (entering.Count == 0)
        {
            return loaded;
        }
        var changes = await ctx.Content.GetEntryChangesAsync(loaded.Entry.Id, ct).ConfigureAwait(false);
        var available = AvailableLocales(loaded, target, changes, excluding: null);
        var fields = type.Fields.Where(f => f.IsMatchedList(MatchedContext.Entry)).ToList();
        foreach (var locale in entering)
        {
            var targetPart = loaded.Variant(locale)!;
            var sources = available.Where(l => l != locale && loaded.Variant(l) is { } p && (p.Draft is not null || p.Published is not null))
                .OrderBy(l => loaded.Variant(l)?.Draft is null ? 1 : 0)
                .ThenBy(l => l, StringComparer.Ordinal)
                .ToList();
            if (sources.Count == 0)
            {
                continue;
            }
            var reference = loaded.Variant(sources[0])!.CurrentFields;
            var targetBefore = targetPart.CurrentFields;
            var targetAfter = (JsonObject)targetBefore.DeepClone();
            var changed = new List<string>();
            foreach (var field in fields)
            {
                var targetList = targetBefore[field.Key] as JsonArray;
                var sourceList = reference[field.Key] as JsonArray;
                var aligned = MatchedLists.Carry(ctx.Schema, field, MatchedContext.Entry, targetList, sourceList, targetList);
                var unionList = aligned.List;
                var sourceKeys = sourceList is null ? [] : MatchedLists.IndexItems(ctx.Schema, field, MatchedContext.Entry, sourceList).Keys.ToHashSet(StringComparer.Ordinal);
                var present = MatchedLists.IndexItems(ctx.Schema, field, MatchedContext.Entry, unionList).Keys.ToHashSet(StringComparer.Ordinal);
                foreach (var node in targetList ?? [])
                {
                    if (node is not JsonObject item || item["key"] is not JsonValue keyValue ||
                        keyValue.GetValueKind() != System.Text.Json.JsonValueKind.String ||
                        keyValue.GetValue<string>() is not { } key || sourceKeys.Contains(key) || present.Contains(key))
                    {
                        continue;
                    }
                    var used = new HashSet<string>(sourceKeys, StringComparer.Ordinal);
                    used.UnionWith(present);
                    if (MatchedLists.PruneKeys(ctx.Schema, field, MatchedContext.Entry, new JsonArray((JsonNode)item.DeepClone()), used.Contains) is JsonArray { Count: > 0 } pruned &&
                        pruned[0] is JsonObject)
                    {
                        var kept = (JsonObject)pruned[0]!.DeepClone();
                        unionList.Add((JsonNode)kept);
                        foreach (var nested in MatchedLists.IndexItems(ctx.Schema, field, MatchedContext.Entry, new JsonArray((JsonNode)kept.DeepClone())).Keys)
                        {
                            present.Add(nested);
                        }
                    }
                }
                if (!JsonNode.DeepEquals(targetList, unionList))
                {
                    targetAfter[field.Key] = unionList;
                    changed.Add(field.Key);
                }
            }
            if (changed.Count == 0)
            {
                continue;
            }
            var lostFields = fields.Where(f => changed.Contains(f.Key, StringComparer.Ordinal) &&
                MatchedLists.FindLostTexts(ctx.Schema, f, MatchedContext.Entry, targetBefore[f.Key] as JsonArray, targetAfter[f.Key] as JsonArray))
                .Select(f => f.Key).ToList();
            foreach (var fieldKey in lostFields)
            {
                ctx.Warn(new WriteWarning("textsLost", "/fields/" + fieldKey,
                    $"Aligning the matched list '{fieldKey}' in '{locale}' with the changeset's other languages removed or replaced texts that had been written there; they are kept in {Where(targetPart)}."));
            }
            if (ComponentKeys.FindDuplicate(ctx.Schema, type.Variant, targetAfter) is { } duplicate)
            {
                throw Fail.Validation(ValidationReason.FieldInvalid, "A field value is invalid",
                    $"Aligning the matched list into '{locale}' would use the key '{duplicate.Key}' more than once in that language's draft.",
                    "Give the item another key, or remove the item in that language that holds it.",
                    [new ProblemError(duplicate.Pointer, "fieldInvalid", $"The key '{duplicate.Key}' is already used in '{locale}'")]);
            }
            EntryWrites.CheckFieldWrites(ctx, type, targetBefore, targetAfter, changed);
            var saved = await DraftCompletion.SavePartAsync(ctx, target, parentId, revision, new DraftCompletion.PartWrite(
                targetPart, targetAfter, changed, changed)
            {
                RowFields = changed,
                CheckpointBeforeRemoval = lostFields.Count > 0,
                CheckpointPart = targetPart,
                CarriedOnly = targetPart.Draft is { ChangedFields.Count: > 0 } ? targetPart.Draft.CarriedOnly : true,
            }, ct).ConfigureAwait(false);
            loaded = loaded.WithPart(saved);
        }
        return loaded;
    }

    /// <summary>
    /// Brings a changeset's drafted matched lists together by carrying each drafted language's difference from its
    /// base into the other drafted languages. A draft entering the changeset is an edit: its own difference carries
    /// like an ordinary changeset write, and it is aligned only with what the changeset's drafts changed, never with
    /// the published base. Languages just taken in are applied last, so their changes are not overwritten.
    /// </summary>
    public static async ValueTask<(LoadedEntry Loaded, IReadOnlyList<OtherLocale> OtherLocales)> ReconcileChangesetAsync(
        OperationContext ctx, ResolvedTarget target, LoadedEntry loaded, IReadOnlyList<string> entered,
        long revision, Guid? parentId, CancellationToken ct, bool includePublished = false)
    {
        if (!loaded.Type.HasMatchedList || !loaded.Type.HasVariants || target.Layer is null || ctx.MatchedCarryDisabled)
        {
            return (loaded, []);
        }
        var type = loaded.Type;
        var fields = type.Fields.Where(f => f.IsMatchedList(MatchedContext.Entry)).ToList();
        if (fields.Count == 0)
        {
            return (loaded, []);
        }
        var enteredSet = entered.Where(l => l != PartRow.Invariant).ToHashSet(StringComparer.Ordinal);
        var drafted = loaded.Variants.Values.Where(p => p.Draft is not null)
            .OrderBy(p => p.Locale, StringComparer.Ordinal)
            .ToList();
        if (drafted.Count == 0)
        {
            return (loaded, []);
        }
        var targets = drafted;
        if (includePublished)
        {
            var changes = await ctx.Content.GetEntryChangesAsync(loaded.Entry.Id, ct).ConfigureAwait(false);
            var available = AvailableLocales(loaded, target, changes, excluding: null);
            var live = loaded.Variants.Values
                .Where(p => p.Draft is null && p.Published is not null && available.Contains(p.Locale, StringComparer.Ordinal))
                .OrderBy(p => p.Locale, StringComparer.Ordinal)
                .ToList();
            targets = [.. drafted, .. live];
        }
        var states = targets.ToDictionary(p => p.Locale, p => (Part: p, Base: p.BaseFields, Current: p.CurrentFields), StringComparer.Ordinal);
        // The canonical language is the first entered drafted one, else the first drafted: its invariants
        // and order lead the union, and the other drafts' item differences apply to it.
        var canonical = drafted.Select(p => p.Locale).FirstOrDefault(enteredSet.Contains) ?? drafted[0].Locale;
        var ordered = drafted.Select(p => p.Locale).Where(l => l != canonical).OrderBy(l => enteredSet.Contains(l) ? 1 : 0).ThenBy(l => l, StringComparer.Ordinal).ToList();
        ordered.Add(canonical);
        var changedList = new List<OtherLocale>();
        foreach (var targetPart in targets)
        {
            var targetLocale = targetPart.Locale;
            var targetBefore = targetPart.CurrentFields;
            var targetAfter = (JsonObject)targetBefore.DeepClone();
            var changedFields = new List<string>();
            foreach (var field in fields)
            {
                // The union of every drafted language's current items, led by the canonical language.
                var unionList = states[canonical].Current[field.Key] is JsonArray canonicalList
                    ? (JsonArray)canonicalList.DeepClone()
                    : new JsonArray();
                // First the other drafted languages' differences from their bases,
                // then the canonical one's, so its invariant changes win.
                foreach (var sourceLocale in ordered)
                {
                    var source = states[sourceLocale];
                    var oldList = source.Base[field.Key] as JsonArray;
                    var newList = source.Current[field.Key] as JsonArray;
                    if (JsonNode.DeepEquals(oldList, newList) ||
                        !MatchedLists.Carry(ctx.Schema, field, MatchedContext.Entry, oldList, newList, oldList).Changed)
                    {
                        continue;
                    }
                    unionList = MatchedLists.Carry(ctx.Schema, field, MatchedContext.Entry, oldList, newList, unionList).List;
                }
                // Keys only another drafted language has (unchanged from its base) join the union too.
                var present = MatchedLists.IndexItems(ctx.Schema, field, MatchedContext.Entry, unionList).Keys.ToHashSet(StringComparer.Ordinal);
                foreach (var locale in drafted.Select(p => p.Locale))
                {
                    if (states[locale].Current[field.Key] is not JsonArray list)
                    {
                        continue;
                    }
                    foreach (var node in list)
                    {
                        if (node is JsonObject item && item["key"] is JsonValue keyValue &&
                            keyValue.GetValueKind() == System.Text.Json.JsonValueKind.String &&
                            keyValue.GetValue<string>() is { } key && present.Add(key))
                        {
                            unionList.Add(item.DeepClone());
                        }
                    }
                }
                // A key any drafted language removed from its base is removed from every language: removal wins.
                var removed = new HashSet<string>(StringComparer.Ordinal);
                foreach (var state in states.Values)
                {
                    var baseKeys = MatchedLists.IndexItems(ctx.Schema, field, MatchedContext.Entry, state.Base[field.Key] as JsonArray);
                    var currentKeys = MatchedLists.IndexItems(ctx.Schema, field, MatchedContext.Entry, state.Current[field.Key] as JsonArray);
                    foreach (var key in baseKeys.Keys)
                    {
                        if (!currentKeys.ContainsKey(key))
                        {
                            removed.Add(key);
                        }
                    }
                }
                if (removed.Count > 0)
                {
                    unionList = (MatchedLists.PruneKeys(ctx.Schema, field, MatchedContext.Entry, unionList, removed.Contains) as JsonArray) ?? unionList;
                }
                var targetAfterList = MatchedLists.Carry(ctx.Schema, field, MatchedContext.Entry,
                    targetBefore[field.Key] as JsonArray, unionList, targetBefore[field.Key] as JsonArray).List;
                if (!JsonNode.DeepEquals(targetBefore[field.Key] as JsonArray, targetAfterList))
                {
                    targetAfter[field.Key] = targetAfterList;
                    changedFields.Add(field.Key);
                }
            }
            if (changedFields.Count == 0)
            {
                continue;
            }
            var lostFields = fields.Where(f => changedFields.Contains(f.Key, StringComparer.Ordinal) &&
                MatchedLists.FindLostTexts(ctx.Schema, f, MatchedContext.Entry, targetBefore[f.Key] as JsonArray, targetAfter[f.Key] as JsonArray))
                .Select(f => f.Key).ToList();
            if (ComponentKeys.FindDuplicate(ctx.Schema, type.Variant, targetAfter) is { } duplicate)
            {
                throw Fail.Validation(ValidationReason.FieldInvalid, "A field value is invalid",
                    $"Aligning the matched list into '{targetLocale}' would use the key '{duplicate.Key}' more than once in that language's draft.",
                    "Give the item another key, or remove the item in that language that holds it.",
                    [new ProblemError(duplicate.Pointer, "fieldInvalid", $"The key '{duplicate.Key}' is already used in '{targetLocale}'")]);
            }
            EntryWrites.CheckFieldWrites(ctx, type, targetBefore, targetAfter, changedFields);
            foreach (var fieldKey in lostFields)
            {
                ctx.Warn(new WriteWarning("textsLost", "/fields/" + fieldKey,
                    $"Aligning the matched list '{fieldKey}' in '{targetLocale}' with the changeset's other languages removed or replaced texts that had been written there; they are kept in {Where(targetPart)}."));
            }
            var saved = await DraftCompletion.SavePartAsync(ctx, target, parentId, revision, new DraftCompletion.PartWrite(
                targetPart, targetAfter, changedFields, changedFields)
            {
                RowFields = changedFields,
                CheckpointBeforeRemoval = lostFields.Count > 0,
                CheckpointPart = targetPart,
                CarriedOnly = targetPart.Draft is { ChangedFields.Count: > 0 } ? targetPart.Draft.CarriedOnly : true,
            }, ct).ConfigureAwait(false);
            loaded = loaded.WithPart(saved);
            changedList.Add(new OtherLocale(targetLocale, revision, saved.Draft?.ChangedFields ?? []));
        }
        return (loaded, changedList);
    }

    /// <summary>
    /// Whether a draft exists only because a carry wrote it may publish its language at <paramref name="moment"/>:
    /// the language must be live then, or never have been live yet (a new entry's first publish brings its carried
    /// languages up with the rest). A language taken down or unpublished has published before, so it is left out.
    /// </summary>
    public static bool LiveForPublish(LoadedEntry entry, PartState part, DateTimeOffset moment)
    {
        if (part.Published is null)
        {
            return part.Part.FirstPublishedAt is null && part.LastPublished is null;
        }
        var end = PublishUntilRules.Effective(entry, part.IsInvariant ? null : part.Locale);
        return end is null || end > moment;
    }

    /// <summary>
    /// Splits the parts a publish chose into those to publish and carried-only drafts whose language is not live at
    /// <paramref name="moment"/>. Every place that chooses parts for a publish uses this.
    /// </summary>
    public static (List<PartState> Publish, List<PartState> Skipped) SplitForPublish(LoadedEntry entry, IEnumerable<PartState> pending, DateTimeOffset moment)
    {
        var publish = new List<PartState>();
        var skipped = new List<PartState>();
        foreach (var part in pending)
        {
            if (!part.IsInvariant && part.Draft is { CarriedOnly: true } && !LiveForPublish(entry, part, moment))
            {
                skipped.Add(part);
            }
            else
            {
                publish.Add(part);
            }
        }
        return (publish, skipped);
    }

    /// <summary>The warning a publish gives for a carried-only draft whose language is not live then: the draft is kept and the language left out.</summary>
    public static WriteWarning SkippedLanguageWarning(PartState part) =>
        new("languageNotLive", "/fields",
            $"The draft in '{part.Locale}' exists only because a matched list carried changes to it, and '{part.Locale}' is not live at the moment of publishing; the draft is kept and the language is left out.");

    /// <summary>Notes the warning for each carried-only language a publish leaves out; called only for what is being published.</summary>
    public static void WarnSkipped(OperationContext ctx, IEnumerable<EntryOutcome> outcomes)
    {
        foreach (var outcome in outcomes)
        {
            foreach (var skipped in outcome.Plan.SkippedCarried)
            {
                ctx.Warn(SkippedLanguageWarning(skipped));
            }
        }
    }

    /// <summary>
    /// Rule 13: after a publish of some languages, applies the item difference between each published language's old
    /// and new published version to the shared drafts of the languages left out, by key through
    /// <see cref="MatchedLists.Carry"/>. A language taken down by the same publish is included, as a carried-only draft.
    /// A skipped carried-only draft applies only its own base-to-draft difference. Drafts in other changesets are not
    /// read or written. Texts that go are checkpointed and warned; an edit lease on a language carried to warns
    /// <c>leasedBy</c> and never refuses the publish. Returns the entry with the shared drafts written for a
    /// shared-layer publish.
    /// </summary>
    public static async ValueTask<LoadedEntry> CarryAfterPublishAsync(OperationContext ctx, EntryOutcome outcome, LoadedEntry after,
        Func<ValueTask<long>> revision, Guid? parentId, CancellationToken ct)
    {
        var type = outcome.Before.Type;
        if (!type.HasMatchedList || !type.HasVariants || ctx.MatchedCarryDisabled)
        {
            return after;
        }
        var fields = type.Fields.Where(f => f.IsMatchedList(MatchedContext.Entry)).ToList();
        if (fields.Count == 0)
        {
            return after;
        }
        var published = outcome.Published.Where(p => !p.After.IsInvariant && p.After.Published is not null).ToList();
        var publishedLocales = published.Select(p => p.After.Locale).ToHashSet(StringComparer.Ordinal);
        // A language left out is carried to even when this publish takes it down: its shared draft gets the change
        // as a carried-only draft, so it does not bring the language back.
        var candidates = outcome.Before.Variants.Keys.Union(outcome.After.Variants.Keys, StringComparer.Ordinal)
            .Where(locale => !publishedLocales.Contains(locale))
            .Order(StringComparer.Ordinal)
            .ToList();
        var skippedByLocale = outcome.Plan.SkippedCarried
            .GroupBy(p => p.Locale, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var locale in candidates)
        {
            // Use the after-state part: a language this publish took down has its part row unpublished there,
            // and saving the before-state row back would publish it again.
            var part = after.Variant(locale) ?? outcome.Before.Variant(locale);
            if (part is null)
            {
                continue;
            }
            var sharedPart = outcome.Before.Layer is null
                ? part
                : part with { Layer = null, Draft = part.SharedInChangeset, SharedInChangeset = null };
            if (sharedPart.Published is null && sharedPart.Draft is null && sharedPart.LastPublished is null)
            {
                continue;
            }
            var beforeFields = sharedPart.CurrentFields;
            var afterFields = (JsonObject)beforeFields.DeepClone();
            var changed = new List<string>();
            var lostFields = new List<string>();

            // A skipped carried-only draft stays in the shared drafts. Apply only its own base-to-draft difference,
            // so items that only the shared draft has stay there.
            if (outcome.Before.Layer is not null && skippedByLocale.TryGetValue(locale, out var skipped))
            {
                var skippedBase = skipped.BaseFields;
                var skippedFields = skipped.CurrentFields;
                foreach (var field in fields)
                {
                    var oldList = skippedBase[field.Key] as JsonArray;
                    var newList = skippedFields[field.Key] as JsonArray;
                    if (JsonNode.DeepEquals(oldList, newList) ||
                        !MatchedLists.Carry(ctx.Schema, field, MatchedContext.Entry, oldList, newList, oldList).Changed)
                    {
                        continue;
                    }
                    var carried = MatchedLists.Carry(ctx.Schema, field, MatchedContext.Entry, oldList, newList, afterFields[field.Key] as JsonArray);
                    if (!carried.Changed)
                    {
                        continue;
                    }
                    afterFields[field.Key] = carried.List;
                    if (!changed.Contains(field.Key, StringComparer.Ordinal))
                    {
                        changed.Add(field.Key);
                    }
                    if (carried.OtherLostTexts && !lostFields.Contains(field.Key, StringComparer.Ordinal))
                    {
                        lostFields.Add(field.Key);
                    }
                }
            }

            foreach (var field in fields)
            {
                foreach (var (beforePart, afterPart) in published)
                {
                    var oldVersion = beforePart.Published ?? beforePart.LastPublished;
                    var oldList = (oldVersion is null ? null : beforePart.Schema.Upgrade(oldVersion.Data))?[field.Key] as JsonArray;
                    var newList = (afterPart.Published is null ? null : afterPart.Schema.Upgrade(afterPart.Published.Data))?[field.Key] as JsonArray;
                    if (JsonNode.DeepEquals(oldList, newList) ||
                        !MatchedLists.Carry(ctx.Schema, field, MatchedContext.Entry, oldList, newList, oldList).Changed)
                    {
                        continue;
                    }
                    var carried = MatchedLists.Carry(ctx.Schema, field, MatchedContext.Entry, oldList, newList, afterFields[field.Key] as JsonArray);
                    if (!carried.Changed)
                    {
                        continue;
                    }
                    afterFields[field.Key] = carried.List;
                    if (!changed.Contains(field.Key, StringComparer.Ordinal))
                    {
                        changed.Add(field.Key);
                    }
                    if (carried.OtherLostTexts && !lostFields.Contains(field.Key, StringComparer.Ordinal))
                    {
                        lostFields.Add(field.Key);
                    }
                }
            }
            if (changed.Count == 0)
            {
                continue;
            }
            if (ComponentKeys.FindDuplicate(ctx.Schema, type.Variant, afterFields) is { } duplicate)
            {
                throw Fail.Validation(ValidationReason.FieldInvalid, "A field value is invalid",
                    $"Carrying the matched list into '{locale}' would use the key '{duplicate.Key}' more than once in that language's draft.",
                    "Give the item another key, or remove the item in that language that holds it.",
                    [new ProblemError(duplicate.Pointer, "fieldInvalid", $"The key '{duplicate.Key}' is already used in '{locale}'")]);
            }
            foreach (var fieldKey in lostFields)
            {
                ctx.Warn(new WriteWarning("textsLost", "/fields/" + fieldKey,
                    $"Carrying the matched list '{fieldKey}' into '{locale}' after publishing removed or replaced texts that had been written there; they are kept in {Where(sharedPart)}."));
            }
            await EditLeases.WarnCarryAsync(ctx, outcome.Before.Entry.Id, locale, ct).ConfigureAwait(false);
            var rev = await revision().ConfigureAwait(false);
            var saved = await DraftCompletion.SavePartAsync(ctx, ResolvedTarget.Shared, parentId, rev, new DraftCompletion.PartWrite(
                sharedPart, afterFields, changed, changed)
            {
                RowFields = changed,
                CheckpointBeforeRemoval = lostFields.Count > 0,
                CheckpointBefore = beforeFields,
                CheckpointPart = sharedPart,
                CarriedOnly = sharedPart.Draft is { ChangedFields.Count: > 0 } ? sharedPart.Draft.CarriedOnly : true,
                SkipAccessChecks = true,
            }, ct).ConfigureAwait(false);
            if (outcome.Before.Layer is null)
            {
                after = after.WithPart(saved);
            }
        }
        return after;
    }

    /// <summary>The languages a layer has and the changeset doesn't take down: what carrying and a new language's source choose from.</summary>
    private static List<string> AvailableLocales(LoadedEntry loaded, ResolvedTarget target, IReadOnlyList<ChangeRow>? changes, string? excluding = null)
    {
        var layerChanges = target.Layer is { } layer
            ? (changes ?? []).Where(c => c.EntryId == loaded.Entry.Id && c.ChangesetId == layer).ToList()
            : [];
        var allDown = layerChanges.Any(c => c.Kind == ChangeKinds.Delete || (c.Kind == ChangeKinds.Unpublish && c.Locale is null));
        if (allDown)
        {
            return [];
        }
        return [.. loaded.Variants.Values
            .Where(p => p.Exists && p.Locale != excluding && !layerChanges.Any(c => c.Kind == ChangeKinds.Unpublish && c.Locale == p.Locale))
            .Select(p => p.Locale)
            .Order(StringComparer.Ordinal)];
    }

    /// <summary>
    /// The language a new language without <c>from</c> starts its matched items from: the entry's default language when
    /// it has one, else the first language it has (in its site's order). Null when the entry has no other language yet.
    /// </summary>
    private static string? SourceLocale(ContentSchema schema, LoadedEntry loaded, ContentTypeSchema type, ResolvedTarget target,
        IReadOnlyList<ChangeRow>? changes, string? excluding = null)
    {
        if (!type.HasVariants)
        {
            return null;
        }
        var visible = AvailableLocales(loaded, target, changes, excluding).ToHashSet(StringComparer.Ordinal);
        if (visible.Count == 0)
        {
            return null;
        }
        var defaultLocale = EntryLoader.DefaultLocale(schema, loaded.Entry.SiteId);
        if (visible.Contains(defaultLocale))
        {
            return defaultLocale;
        }
        foreach (var locale in EntryLoader.EntryLocales(schema, loaded.Entry))
        {
            if (visible.Contains(locale))
            {
                return locale;
            }
        }
        return visible.Order(StringComparer.Ordinal).First();
    }

    /// <summary>Where the texts a write removed or replaced are still held.</summary>
    private static string Where(PartState? part) =>
        part is { Draft: not null } ? "a checkpoint in the entry's history"
        : part is { Base: not null } ? "the published version"
        : part is { SharedDraft: not null } ? "the shared draft"
        : "the entry's history";

    /// <summary>Asks the policy for the right to change one language, as every matched-list carry does.</summary>
    private static async ValueTask<Problem?> CheckLocaleAsync(OperationContext ctx, LoadedEntry loaded, string locale, IReadOnlyList<string> permissions, CancellationToken ct)
    {
        var place = await EntryLimits.PlaceAsync(ctx, loaded, [locale], ct).ConfigureAwait(false);
        return ctx.Policy.AuthorizeEntries(ctx.Actor, ctx.Operation, permissions, [place]);
    }

    /// <summary>
    /// Whether the actor may add, move or remove items in the entry's matched lists where it was loaded: it must hold
    /// <c>content.write</c> for this language and every other language the change reaches in this layer. This is the
    /// same check <see cref="SaveAsync"/> refuses by, also for a grant limited to some languages.
    /// </summary>
    internal static async ValueTask<bool> MayChangeItemsAsync(OperationContext ctx, LoadedEntry loaded, string? locale, CancellationToken ct)
    {
        if (!loaded.Type.HasMatchedList || EntryLimits.Unlimited(ctx, [Access.Permissions.ContentWrite]))
        {
            return true;
        }
        if (locale is null || !loaded.Type.HasVariants || !ctx.Actor.HasPermission(Access.Permissions.ContentWrite))
        {
            return false;
        }
        var reaches = loaded.Layer is null
            ? loaded.Variants.Values.Where(p => p.Exists && p.Locale != locale).Select(p => p.Locale).ToList()
            : loaded.Variants.Values.Where(p => p.Locale != locale).Select(p => p.Locale).ToList();
        reaches.Add(locale);
        foreach (var at in reaches)
        {
            if (await CheckLocaleAsync(ctx, loaded, at, [Access.Permissions.ContentWrite], ct).ConfigureAwait(false) is not null)
            {
                return false;
            }
        }
        return true;
    }


    /// <summary>Refuses a write that needs the right to change languages the actor's grant leaves out, naming them all.</summary>
    internal static void RefuseForLocales(OperationContext ctx, LoadedEntry loaded, IReadOnlyList<string> locales, IReadOnlyList<string> fields, string permission)
    {
        var ordered = locales.Order(StringComparer.Ordinal).ToList();
        var localeText = string.Join(", ", ordered.Select(l => $"'{l}'"));
        var variants = ordered.Count == 1 ? "variant" : "variants";
        var fieldText = string.Join("', '", fields);
        var list = fields.Count == 1 ? $" '{fieldText}'" : "s";
        throw Fail.Refused(RefusedReason.MissingPermission,
            $"Changing the matched list{list} in the entry's {localeText} {variants} (carried from the language written) needs the permission '{permission}', which {ctx.Actor.Name ?? ctx.Actor.Id}'s grant doesn't cover there (its limits leave it out).",
            "Change only texts in one language, or ask for a grant that covers every language the entry has.",
            [.. fields.Select(f => new ProblemError("/fields/" + f, "missingPermission", $"changing the matched list also changes the {localeText} {variants}") { Entry = loaded.Entry.Id })]);
    }
}
