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

        /// <summary>Where the written language's texts were held before this write, when a language entering the changeset has a draft now that it didn't have before.</summary>
        public PartState? WriterHistory { get; init; }

        /// <summary>Languages that entered the changeset from their published version in this write, so their old texts are held by the published version.</summary>
        public IReadOnlySet<string>? PublishedLanguages { get; init; }

        /// <summary>
        /// What the versions named by <see cref="UpdateEntry.RestoreTexts"/> hold, by locale and top-level field: items
        /// or objects the carry brings back take their texts from here. A language the write changed without losing a
        /// text has no entry.
        /// </summary>
        public IReadOnlyDictionary<string, JsonObject>? RestoredFields { get; set; }

        /// <summary>Languages whose named version is gone or can't be read: their items come back without texts, with a warning.</summary>
        public IReadOnlySet<string>? MissingRestoreVersions { get; set; }

        /// <summary>In a changeset with restore texts: the languages that may receive the carried items (those with a draft in the layer).</summary>
        public IReadOnlySet<string>? AllowedLocales { get; set; }

        /// <summary>The revision of the write being undone, to tell whether another language changed since.</summary>
        public long? UndoneRevision { get; set; }

        private ContentTypeSchema Type => Loaded.Type;

        /// <summary>
        /// A new variant starts each matched list from the entry's default language (or the first language it has) with
        /// every per-language field empty, keeping keys, types, shared references and invariant item fields. Fields the
        /// write gives in <paramref name="skipFields"/> stay as it gives them. Callers that continue an existing language
        /// check <see cref="StartsFresh"/> first.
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
                    var history = WriterHistory ?? Loaded.Variant(writerLocale);
                    Operation?.Warn(new WriteWarning("textsLost", "/fields/" + field.Key,
                        $"Changing the matched list '{field.Key}' in '{writerLocale}' removed or replaced texts that had been written there; they are kept in {Where(history)}.") { Locales = [writerLocale] });
                }
                writerLost |= probe.WriterLostTexts;
                carries[field.Key] = probe.Changed;
            }
            foreach (var locale in MatchedWrites.AvailableLocales(Loaded, Target, Changes, writerLocale))
            {
                if (AllowedLocales is not null && !AllowedLocales.Contains(locale))
                {
                    continue;
                }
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
                    JsonArray? restoredList = RestoredFields is not null && RestoredFields.TryGetValue(locale, out var restoredFields) &&
                        restoredFields.TryGetPropertyValue(field.Key, out var restoredValue)
                        ? restoredValue as JsonArray : null;
                    if (restoredList is not null && UndoneRevision is { } undone && part.FieldRevision(field.Key) > undone)
                    {
                        Operation?.Warn(new WriteWarning("textsKept", "/fields/" + field.Key,
                            $"The matched list '{field.Key}' in '{locale}' changed since the write being undone; those changes are kept and the texts that come back are put in beside them.") { Locales = [locale] });
                    }
                    var carried = MatchedLists.Carry(Schema, field, MatchedContext.Entry,
                        writerBefore[field.Key] as JsonArray, writerAfter[field.Key] as JsonArray, before[field.Key] as JsonArray,
                        step: null, restored: restoredList);
                    writerLost |= carried.WriterLostTexts;
                    if (!carried.Changed)
                    {
                        continue;
                    }
                    if (MissingRestoreVersions?.Contains(locale) == true)
                    {
                        Operation?.Warn(new WriteWarning("textsNotRestored", "/fields/" + field.Key,
                            $"The version to bring back the texts of matched list '{field.Key}' in '{locale}' is gone or can't be read; the items come back without their texts.") { Locales = [locale] });
                    }
                    after[field.Key] = carried.List;
                    changed.Add(field.Key);
                    if (carried.OtherLostTexts)
                    {
                        var wherePart = PublishedLanguages?.Contains(locale) == true ? part with { Draft = null } : part;
                        Operation?.Warn(new WriteWarning("textsLost", "/fields/" + field.Key,
                            $"Carrying the matched list '{field.Key}' into '{locale}' removed or replaced texts that had been written there; they are kept in {Where(wherePart)}.") { Locales = [locale] });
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
            return new CarryPlan(locales, writerLost, checkedLocales, changedFields);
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
    internal sealed record CarryPlan(IReadOnlyList<LocaleCarry> Locales, bool WriterLostTexts,
        IReadOnlyList<string>? CheckedLocales = null, IReadOnlyList<string>? CheckedFields = null)
    {
        public static CarryPlan None { get; } = new([], false);

        /// <summary>True when saving the plan writes or checks rights for at least one language.</summary>
        public bool HasWork => Locales.Count > 0 || CheckedLocales is { Count: > 0 };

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
            OperationContext ctx, LoadedEntry after, ResolvedTarget target, long revision, Guid? parentId, CancellationToken ct,
            Action<string, VersionRow>? onCheckpoint = null) =>
            MatchedWrites.SaveAsync(ctx, after, target, this, revision, parentId, ct, onCheckpoint);
    }

    private static async ValueTask<(LoadedEntry Loaded, IReadOnlyList<OtherLocale> OtherLocales)> SaveAsync(
        OperationContext ctx, LoadedEntry after, ResolvedTarget target, CarryPlan plan, long revision, Guid? parentId, CancellationToken ct,
        Action<string, VersionRow>? onCheckpoint = null)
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
        await RequireRightsAsync(ctx, after, guardedLocales, _ => guardedFields, ct).ConfigureAwait(false);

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
                OnCheckpoint = onCheckpoint is null ? null : version => onCheckpoint(carry.Locale, version),
            }, ct).ConfigureAwait(false);
            after = after.WithPart(saved);
            result.Add(new OtherLocale(carry.Locale, revision, saved.Draft?.ChangedFields ?? []));
        }
        return (after, result);
    }

    /// <summary>
    /// A language's shared draft has changes of its own. An unpublished language's empty draft has none and does not
    /// enter a changeset on its own.
    /// </summary>
    internal static bool HasSharedDraft(PartState part) => part.SharedDraft is { ChangedFields.Count: > 0 };

    /// <summary>
    /// Whether a language has no published version and no draft changes of its own: it is new, has no draft at all, or
    /// is a never-published language whose only draft went away and left an empty shared draft. Its matched lists
    /// start from another language's items with empty texts, as when it is added. A never-published language with a
    /// draft change of its own, including a list the person emptied on purpose, is not fresh.
    /// </summary>
    public static bool StartsFresh(PartState? part)
    {
        if (part is null)
        {
            return true;
        }
        if (part.Published is not null || part.LastPublished is not null)
        {
            return false;
        }
        var draft = part.Draft ?? part.SharedDraft;
        return draft is null || (draft.ChangedFields.Count == 0 && draft.Conflicts.Count == 0);
    }

    /// <summary>
    /// A patch of a language that starts again (<see cref="StartsFresh"/>), whose matched lists were read as empty: what
    /// it gives in a matched list, whole or by a path into it, keeps the items of <paramref name="start"/> that the whole patch
    /// names nowhere, before its own, and a list it unsets stays as it starts. Without this, sending back what a read returned
    /// would remove every item in every language. An item that an op removes is not kept.
    /// </summary>
    public static UpdateEntry KeepUnseenItems(ContentSchema schema, ContentTypeSchema type, UpdateEntry op, JsonObject start)
    {
        var (set, ops, unset) = (op.Set, op.Ops, op.Unset);
        if (unset?.Any(path => TopMatchedList(type, path) is not null) == true)
        {
            var positions = new ItemPositions();
            var nested = unset.Where(path => EntryWrites.TopField(path) != path && set?.ContainsKey(path) != true &&
                TopMatchedList(type, path) is not null && Drafts.TryResolveField(type, start, path, positions, out var field, out var context, out var isItem) &&
                !isItem && field.IsMatchedList(context)).ToHashSet(StringComparer.Ordinal);
            if (nested.Count > 0)
            {
                // As a list given empty: an item it held may be named elsewhere in the patch.
                set = (JsonObject?)set?.DeepClone() ?? [];
                foreach (var path in nested)
                {
                    set[path] = new JsonArray();
                }
            }
            unset = [.. unset.Where(path => !nested.Contains(path) && !(EntryWrites.TopField(path) == path && TopMatchedList(type, path) is not null))];
        }
        (set, ops) = KeepUnseenItems(schema, type, set, ops, start);
        return op with { Set = set, Ops = ops, Unset = unset };
    }

    /// <summary>The same for a set of fields, as <c>entries.addLocale</c> gives them.</summary>
    public static JsonObject KeepUnseenItems(ContentSchema schema, ContentTypeSchema type, JsonObject set, JsonObject start) =>
        KeepUnseenItems(schema, type, set, null, start).Set!;

    private static (JsonObject? Set, IReadOnlyList<FieldOp>? Ops) KeepUnseenItems(ContentSchema schema, ContentTypeSchema type, JsonObject? set,
        IReadOnlyList<FieldOp>? ops, JsonObject start)
    {
        var positions = new ItemPositions();
        foreach (var top in (set ?? []).Select(p => p.Key).Concat((ops ?? []).Select(o => o.Path))
            .Select(path => TopMatchedList(type, path)).OfType<FieldSchema>().Distinct().ToList())
        {
            var items = MatchedLists.IndexItems(schema, top, MatchedContext.Entry, start[top.Key]);
            var given = new JsonObject((set ?? []).Where(p => TopMatchedList(type, p.Key) == top).Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone())));
            var paths = Drafts.LayPaths(type, start, given, items.GetValueOrDefault);
            var inserts = new List<(int Index, FieldSchema Field, MatchedContext Context, JsonObject Value)>();
            for (var i = 0; i < (ops?.Count ?? 0); i++)
            {
                if (ops![i] is { Op: "insert", Value: JsonObject value } insert && TopMatchedList(type, insert.Path) == top &&
                    Drafts.TryResolveField(type, start, insert.Path, positions, out var field, out var context, out _))
                {
                    inserts.Add((i, field, context, value));
                }
            }

            // Every key the patch leaves somewhere: an inner path's value is in its outer one's already.
            var named = new HashSet<string>(StringComparer.Ordinal);
            foreach (var path in paths.Where(p => !p.IsInner))
            {
                named.UnionWith(MatchedLists.IndexItems(schema, path.Field, path.Context, path.IsItem ? new JsonArray(path.After?.DeepClone()) : path.After).Keys);
            }
            foreach (var (_, field, context, value) in inserts)
            {
                named.UnionWith(MatchedLists.IndexItems(schema, field, context, new JsonArray(value.DeepClone())).Keys);
            }

            var unseen = new MatchedLists.UnseenState(schema, items, named.Contains);
            if (paths.Count > 0)
            {
                set = (JsonObject)set!.DeepClone();
                foreach (var path in paths)
                {
                    set[path.Path] = unseen.Keep(path.Field, path.Context, path.IsItem, path.Before, path.After);
                }
            }
            if (inserts.Count > 0)
            {
                var kept = ops!.ToArray();
                foreach (var (index, field, context, value) in inserts)
                {
                    kept[index] = kept[index] with { Value = unseen.Keep(field, context, isItem: true, null, value) };
                }
                ops = kept;
            }
        }
        return (set, ops);
    }

    /// <summary>The entry's matched list that a path is in, or null.</summary>
    private static FieldSchema? TopMatchedList(ContentTypeSchema type, string path) =>
        UpdateEntryHandler.FieldOf(type, path) is { } field && field.IsMatchedList(MatchedContext.Entry) ? field : null;

    /// <summary>Whether the changeset takes the language down (unpublishes it, or deletes the entry).</summary>
    private static bool TakenDown(IReadOnlyList<ChangeRow> changes, Guid entryId, string locale) =>
        changes.Any(c => c.EntryId == entryId &&
            (c.Kind == ChangeKinds.Delete || (c.Kind == ChangeKinds.Unpublish && (c.Locale is null || c.Locale == locale))));

    /// <summary>
    /// Rule 1: the languages that come along when one language's shared draft enters a changeset of an entry whose type
    /// has a matched list and variants: every variant that has a shared draft with changes, isn't drafted in the
    /// changeset yet and isn't taken down by it. Empty for other types.
    /// </summary>
    public static List<string> ComingAlong(LoadedEntry loaded, IReadOnlyList<ChangeRow> changes, IEnumerable<string> entering)
    {
        var type = loaded.Type;
        if (!type.HasMatchedList || !type.HasVariants || loaded.Layer is null)
        {
            return [];
        }
        var entered = entering.ToHashSet(StringComparer.Ordinal);
        return [.. loaded.Variants.Values
            .Where(p => !entered.Contains(p.Locale) && p.Draft is null && HasSharedDraft(p) &&
                !TakenDown(changes, loaded.Entry.Id, p.Locale))
            .Select(p => p.Locale)
            .Order(StringComparer.Ordinal)];
    }

    /// <summary>What bringing languages into a changeset did, in memory, before any draft is saved.</summary>
    internal sealed record EnteringStep(
        LoadedEntry Original,
        LoadedEntry Loaded,
        IReadOnlyList<string> Entering,
        IReadOnlyList<string> Companions,
        EnteringPlan Plan,
        IReadOnlyDictionary<string, bool> CarriedOnly,
        IReadOnlySet<string> EnteredFromPublished,
        long? Revision,
        bool MayStayOut)
    {
        public static EnteringStep None(LoadedEntry loaded) =>
            new(loaded, loaded, [], [], new EnteringPlan(loaded, []), new Dictionary<string, bool>(), new HashSet<string>(), null, false);
    }

    /// <summary>
    /// Brings languages into a changeset: who comes along (a language entering from the shared draft brings the
    /// other shared drafts), rights, the taken-down check against this changeset only, the fork (from the
    /// shared draft or the published version), the reconciliation plan, and which new drafts are carried only.
    /// Nothing is saved; the caller carries its write's own difference and decides which entered languages stay out.
    /// The caller checks the leases of the languages it writes, with the fields that change there, before the first save.
    /// </summary>
    internal static async ValueTask<EnteringStep> EnterAsync(OperationContext ctx, ResolvedTarget target, LoadedEntry loaded,
        IReadOnlyList<ChangeRow> changes, IReadOnlyList<string> requested, bool bringCompanions, bool allowStayOut,
        bool includeLiveTargets, long? revision, string? writerLocale, CancellationToken ct)
    {
        if (target.Changeset is not { } changeset)
        {
            return EnteringStep.None(loaded);
        }
        var original = loaded;
        var targetChanges = changes.Where(c => c.ChangesetId == changeset.Id).ToList();
        var candidates = requested
            .Where(l => l != PartRow.Invariant && loaded.Variant(l) is { Draft: null } part && (part.Published is not null || part.SharedDraft is not null))
            .Distinct(StringComparer.Ordinal).ToList();
        if (candidates.Count == 0)
        {
            return EnteringStep.None(loaded);
        }
        var fromShared = candidates.Where(l => loaded.Variant(l) is { Published: null, SharedDraft: not null })
            .ToHashSet(StringComparer.Ordinal);
        var companions = new List<string>();
        if (bringCompanions)
        {
            foreach (var locale in candidates.Where(fromShared.Contains).Order(StringComparer.Ordinal))
            {
                foreach (var companion in ComingAlong(loaded, targetChanges, [locale]))
                {
                    if (candidates.Contains(companion, StringComparer.Ordinal) || companions.Contains(companion, StringComparer.Ordinal))
                    {
                        continue;
                    }
                    companions.Add(companion);
                    fromShared.Add(companion);
                }
            }
        }
        var entering = candidates.Concat(companions).Distinct(StringComparer.Ordinal).ToList();
        var existing = loaded.Variants.Values
            .Where(p => p.Draft is not null && !entering.Contains(p.Locale, StringComparer.Ordinal))
            .Select(p => p.Locale).Order(StringComparer.Ordinal).ToList();
        var mayStayOut = allowStayOut && candidates.Count == 1 && loaded.Variant(candidates[0]) is { } writerPart &&
            (writerPart.Published is not null ||
             (companions.Count == 0 && writerPart is { LastPublished: not null, SharedDraft.ChangedFields.Count: 0 }));

        await RequireEnteringAsync(ctx, loaded, changeset.Id, entering, sharedLayer: false, ct, leases: false).ConfigureAwait(false);
        if (companions.Count > 0)
        {
            var asked = candidates.Where(l => loaded.Variant(l) is { Published: null }).Order(StringComparer.Ordinal).ToList();
            WarnEntering(ctx, companions, asked.Count > 0 ? asked : null);
        }
        foreach (var language in entering)
        {
            Forking.EnsureNotTakenDown(loaded.Variant(language)!, targetChanges);
        }
        long stepRevision;
        if (revision is { } given)
        {
            stepRevision = given;
        }
        else if (mayStayOut)
        {
            stepRevision = loaded.Entry.Revision + 1;
        }
        else
        {
            stepRevision = await ctx.Content.NextRevisionAsync(loaded.Entry.Id, ct).ConfigureAwait(false);
        }
        foreach (var language in entering)
        {
            var part = loaded.Variant(language)!;
            var source = fromShared.Contains(language) ? Forking.FromShared : Forking.FromPublished;
            loaded = loaded.WithPart(Forking.Fork(ctx, part, source, stepRevision, out _));
        }
        var plan = await PlanEnteringAsync(ctx, target, loaded, entering, existing, ct, includeLiveTargets).ConfigureAwait(false);
        loaded = plan.Loaded;

        var carriedOnly = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var language in entering)
        {
            bool value;
            if (language == writerLocale)
            {
                value = false;
            }
            else if (fromShared.Contains(language))
            {
                value = loaded.Variant(language)?.Draft?.CarriedOnly ?? false;
            }
            else
            {
                value = true;
            }
            carriedOnly[language] = value;
        }
        var enteredFromPublished = entering.Where(l => !fromShared.Contains(l)).ToHashSet(StringComparer.Ordinal);
        return new EnteringStep(original, loaded, entering, companions, plan, carriedOnly, enteredFromPublished, stepRevision, mayStayOut);
    }

    /// <summary>Puts back the entering languages that the write neither changed nor gave anything to.</summary>
    internal static LoadedEntry LeaveOut(LoadedEntry loaded, EnteringStep step, IReadOnlySet<string> written)
    {
        foreach (var language in step.Entering)
        {
            if (!written.Contains(language) && step.Original.Variant(language) is { } before)
            {
                loaded = loaded.WithPart(before);
            }
        }
        return loaded;
    }

    /// <summary>
    /// Rule 1's rights and leases: every language that comes along into <paramref name="changesetId"/> is checked
    /// before anything is written. A grant that leaves a language out refuses with missingPermission naming every
    /// language it leaves out; a blocking edit lease refuses its own, naming its language. Without <paramref name="leases"/>
    /// the caller checks the leases later.
    /// </summary>
    public static async ValueTask RequireEnteringAsync(OperationContext ctx, LoadedEntry loaded, Guid changesetId,
        IReadOnlyList<string> locales, bool sharedLayer, CancellationToken ct, bool leases = true)
    {
        var ordered = locales.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        if (ordered.Count == 0)
        {
            return;
        }
        if (!EntryLimits.Unlimited(ctx))
        {
            var refused = await RefusedLocalesAsync(ctx, loaded, ordered, ct).ConfigureAwait(false);
            if (refused.Count > 0)
            {
                RefuseEntering(ctx, loaded, refused);
            }
        }
        foreach (var locale in leases ? ordered : [])
        {
            await EditLeases.CheckWriteAsync(ctx, loaded.Entry.Id, locale, changesetId, ct).ConfigureAwait(false);
            if (sharedLayer)
            {
                await EditLeases.CheckWriteAsync(ctx, loaded.Entry.Id, locale, null, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// The warning that names the languages that came along with a language entering a changeset, because an entry
    /// with a matched list keeps its languages together.
    /// </summary>
    public static void WarnEntering(OperationContext ctx, IReadOnlyList<string> coming, IReadOnlyList<string>? asked = null)
    {
        if (coming.Count == 0)
        {
            return;
        }
        var names = string.Join(", ", coming.Order(StringComparer.Ordinal).Select(l => $"'{l}'"));
        var askedNames = asked is { Count: > 0 } ? string.Join(", ", asked.Order(StringComparer.Ordinal).Select(l => $"'{l}'")) : null;
        var with = askedNames is null ? "" : $" with {askedNames}";
        ctx.Warn(new WriteWarning("languagesEntered", null,
            $"The shared drafts of {names} entered the changeset{with}, because the entry has a matched list and its languages go into a changeset together.") { Locales = [.. coming.Order(StringComparer.Ordinal)] });
    }

    private static async ValueTask<List<string>> RefusedLocalesAsync(OperationContext ctx, LoadedEntry loaded, IEnumerable<string> locales, CancellationToken ct)
    {
        var refused = new List<string>();
        foreach (var locale in locales.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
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
        return refused;
    }

    /// <summary>
    /// Checks the actor may change each locale and write the changed fields there: the grant, then the field rights.
    /// A refusal names every language left out, before any part is written.
    /// </summary>
    internal static async ValueTask RequireRightsAsync(OperationContext ctx, LoadedEntry loaded, IReadOnlyList<string> locales,
        Func<string, IReadOnlyList<string>> fieldsOf, CancellationToken ct)
    {
        if (!EntryLimits.Unlimited(ctx))
        {
            var refused = await RefusedLocalesAsync(ctx, loaded, locales, ct).ConfigureAwait(false);
            if (refused.Count > 0)
            {
                var fields = locales.SelectMany(l => fieldsOf(l)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
                RefuseForLocales(ctx, loaded, refused, fields, Access.Permissions.ContentWrite);
            }
        }
        var denied = new List<(string Locale, string Field, string Permission)>();
        foreach (var locale in locales)
        {
            var rights = await FieldRights.ForAsync(ctx, loaded, locale, ct).ConfigureAwait(false);
            foreach (var fieldKey in fieldsOf(locale))
            {
                if (loaded.Type.FindField(fieldKey) is { } field && !EntryWrites.ReadOnly(field) && !rights.CanWrite(field, localized: true))
                {
                    denied.Add((locale, fieldKey, field.MissingPermission(ctx.Actor) ?? field.RequiredPermissions.FirstOrDefault() ?? Access.Permissions.ContentWrite));
                }
            }
        }
        if (denied.Count > 0)
        {
            RefuseForLocales(ctx, loaded, [.. denied.Select(d => d.Locale).Distinct().Order(StringComparer.Ordinal)],
                [.. denied.Select(d => d.Field).Distinct().Order(StringComparer.Ordinal)], denied[0].Permission);
        }
    }

    private static void RefuseEntering(OperationContext ctx, LoadedEntry loaded, IReadOnlyList<string> locales)
    {
        var ordered = locales.Order(StringComparer.Ordinal).ToList();
        var localeText = string.Join(", ", ordered.Select(l => $"'{l}'"));
        var variants = ordered.Count == 1 ? "variant" : "variants";
        var permission = Access.Permissions.ContentWrite;
        throw Fail.Refused(RefusedReason.MissingPermission,
            $"The matched list brings the entry's {localeText} {variants} into the changeset together with the language asked for, and that needs the permission '{permission}', which {ctx.Actor.Name ?? ctx.Actor.Id}'s grant doesn't cover there (its limits leave it out).",
            "Ask for a grant that covers every language the entry has, or leave their shared drafts out of the changeset.",
            [.. ordered.Select(l => new ProblemError("/entries/" + loaded.Entry.Id, "missingPermission", $"the matched list also brings '{l}' into the changeset") { Entry = loaded.Entry.Id, Locale = l })]);
    }

    private static bool HasDifference(ContentSchema schema, FieldSchema field, JsonArray? oldList, JsonArray? newList) =>
        !JsonNode.DeepEquals(oldList, newList) &&
        MatchedLists.Carry(schema, field, MatchedContext.Entry, oldList, newList, oldList).Changed;

    /// <summary>Whether a write changes the items, order or invariant values of a matched field.</summary>
    public static bool Changes(ContentSchema schema, FieldSchema field, JsonNode? before, JsonNode? after) =>
        HasDifference(schema, field, before as JsonArray, after as JsonArray);

    /// <summary>The live languages without a draft in the target layer, which get a carried-only draft when a write there has a difference for them.</summary>
    public static List<string> LiveUndrafted(OperationContext ctx, LoadedEntry loaded, ResolvedTarget target, IReadOnlyList<ChangeRow>? changes) =>
        [.. AvailableLocales(loaded, target, changes, excluding: null)
            .Where(l => loaded.Variant(l) is { Draft: null })
            .Order(StringComparer.Ordinal)];

    /// <summary>One draft write the reconciliation planned, before it is saved.</summary>
    internal sealed record ReconcileWrite(string Locale, PartState Part, JsonObject Before, JsonObject After,
        List<string> ChangedFields, List<string> LostFields)
    {
        public List<(string Field, string Item)> LostItems { get; } = [];

        /// <summary>
        /// The values field rules compare the write with, when items came back first: their protected values are stored
        /// already, so putting them back writes none.
        /// </summary>
        public JsonObject? Restored { get; init; }
    }

    /// <summary>What reconciling languages that enter a changeset plans, before anything is saved.</summary>
    internal sealed record EnteringPlan(LoadedEntry Loaded, IReadOnlyList<ReconcileWrite> Writes);

    /// <summary>
    /// Plans how the languages of a changeset are kept alike when languages enter it. Every language with a
    /// difference is a source, in the site's order of languages: existing drafts' differences first, then entering
    /// drafts', each carried into every other entering draft, existing draft and live language without a changeset
    /// draft. A changed matched field is compared with the published version it was edited from (its stored base
    /// version), not with what is published now, so an item published since the edit stays in languages that have it.
    /// For a never-published language the base is the live list its draft started from, or empty when none was live;
    /// an untouched never-published list carries nothing and only receives. The changeset's own invariant values and
    /// order win, keeping the shared value in a checkpoint and warning with textsLost naming the item. Texts that are
    /// lost are checkpointed and warned the same way. The returned loaded entry has each changed draft's view updated
    /// in memory; nothing is saved.
    /// </summary>
    internal static async ValueTask<EnteringPlan> PlanEnteringAsync(OperationContext ctx, ResolvedTarget target, LoadedEntry loaded,
        IReadOnlyList<string> entering, IReadOnlyList<string> existing, CancellationToken ct, bool includeLiveTargets = true,
        IReadOnlyDictionary<string, Dictionary<string, JsonObject>>? bringBack = null,
        IReadOnlyDictionary<string, JsonArray>? bringBackTemplates = null,
        IReadOnlyDictionary<string, HashSet<string>>? removedByShared = null)
    {
        var type = loaded.Type;
        if (!type.HasMatchedList || !type.HasVariants || loaded.Layer is null || target.Layer is null || ctx.MatchedCarryDisabled)
        {
            return new EnteringPlan(loaded, []);
        }
        var fields = type.Fields.Where(f => f.IsMatchedList(MatchedContext.Entry)).ToList();
        if (fields.Count == 0)
        {
            return new EnteringPlan(loaded, []);
        }
        var siteOrder = EntryLoader.EntryLocales(ctx.Schema, loaded.Entry);
        int Order(string locale)
        {
            var index = siteOrder.ToList().IndexOf(locale);
            return index < 0 ? int.MaxValue : index;
        }
        var enteringSet = entering.Where(l => l != PartRow.Invariant && loaded.Variant(l) is { Draft: not null })
            .Distinct(StringComparer.Ordinal).OrderBy(Order).ThenBy(l => l, StringComparer.Ordinal).ToList();
        if (enteringSet.Count == 0)
        {
            return new EnteringPlan(loaded, []);
        }
        // A language may be both existing and taken in from its shared draft (changesets.updateScheduled): it is
        // existing for the order of carrying, so its difference goes into the entering languages first.
        var existingSet = existing.Where(l => l != PartRow.Invariant && loaded.Variant(l) is { Draft: not null })
            .Distinct(StringComparer.Ordinal).OrderBy(Order).ThenBy(l => l, StringComparer.Ordinal).ToList();
        var changes = await ctx.Content.GetEntryChangesAsync(loaded.Entry.Id, ct).ConfigureAwait(false);
        // The changeset's existing drafts and the live languages without one are the languages that receive a
        // difference. A language entering from the published version is entering too, and only receives.
        var liveTargets = includeLiveTargets
            ? AvailableLocales(loaded, target, changes, excluding: null).Where(l => loaded.Variant(l) is { Draft: null })
            : [];
        var targets = enteringSet
            .Concat(existingSet)
            .Concat(liveTargets)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(Order).ThenBy(l => l, StringComparer.Ordinal)
            .ToList();
        var locales = enteringSet.Concat(existingSet).Concat(targets).Distinct(StringComparer.Ordinal).ToList();
        var baseFields = await BaseFieldsAsync(ctx, loaded,
            [.. locales.Select(l => loaded.Variant(l)).OfType<PartState>()], fields, ct).ConfigureAwait(false);
        var current = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var locale in locales)
        {
            if (loaded.Variant(locale) is not { } part)
            {
                continue;
            }
            current[locale] = (JsonObject)part.CurrentFields.DeepClone();
        }
        // A never-published language's list that nobody changed: it has no difference and only receives.
        bool Untouched(string locale, FieldSchema field) => loaded.Variant(locale) is { Published: null, LastPublished: null } part &&
            part.Draft?.ChangedFields.Contains(field.Key, StringComparer.Ordinal) != true;
        foreach (var locale in locales)
        {
            foreach (var field in fields.Where(f => Untouched(locale, f)))
            {
                baseFields[locale][field.Key] = loaded.Variant(locale)!.BaseFields[field.Key]?.DeepClone();
            }
        }
        var pending = new Dictionary<string, ReconcileWrite>(StringComparer.Ordinal);
        void Note(string locale, JsonObject before, List<string> changed, List<string> lostFields)
        {
            if (changed.Count == 0)
            {
                return;
            }
            if (pending.TryGetValue(locale, out var prior))
            {
                pending[locale] = prior with
                {
                    After = (JsonObject)current[locale].DeepClone(),
                    ChangedFields = [.. prior.ChangedFields.Concat(changed).Distinct(StringComparer.Ordinal)],
                    LostFields = [.. prior.LostFields.Concat(lostFields).Distinct(StringComparer.Ordinal)],
                };
            }
            else
            {
                pending[locale] = new ReconcileWrite(locale, loaded.Variant(locale)!, (JsonObject)before.DeepClone(), (JsonObject)current[locale].DeepClone(), changed, lostFields);
            }
        }
        // An item the shared drafts removed goes from the changeset's other drafts before they are carried: a value one
        // of them changed in it would otherwise put it back in every language, without its texts.
        foreach (var locale in removedByShared is { Count: > 0 } ? enteringSet.Concat(existingSet).Distinct(StringComparer.Ordinal) : [])
        {
            var before = current[locale];
            var after = (JsonObject)before.DeepClone();
            var changed = new List<string>();
            var lostFields = new List<string>();
            foreach (var field in fields)
            {
                if (removedByShared!.TryGetValue(field.Key, out var gone) &&
                    MatchedLists.PruneKeys(ctx.Schema, field, MatchedContext.Entry, before[field.Key], gone.Contains) is JsonArray left &&
                    !JsonNode.DeepEquals(left, before[field.Key]))
                {
                    after[field.Key] = left;
                    changed.Add(field.Key);
                    if (MatchedLists.FindLostTexts(ctx.Schema, field, MatchedContext.Entry, before[field.Key] as JsonArray, left))
                    {
                        lostFields.Add(field.Key);
                    }
                }
            }
            if (changed.Count > 0)
            {
                current[locale] = after;
                Note(locale, before, changed, lostFields);
            }
        }
        if (bringBack is { Count: > 0 })
        {
            foreach (var locale in enteringSet.Concat(existingSet).Concat(targets).Distinct(StringComparer.Ordinal)
                .OrderBy(Order).ThenBy(l => l, StringComparer.Ordinal))
            {
                if (loaded.Variant(locale) is not { } part)
                {
                    continue;
                }
                var before = current[locale];
                var after = (JsonObject)before.DeepClone();
                var changed = new List<string>();
                foreach (var field in fields)
                {
                    if (!bringBack.TryGetValue(field.Key, out var items) || items.Count == 0)
                    {
                        continue;
                    }
                    var result = MatchedLists.BringBack(ctx.Schema, field, MatchedContext.Entry,
                        before[field.Key] as JsonArray, items.Keys, items,
                        part.SharedDraft is { } shared ? part.Schema.Upgrade(shared.Data)[field.Key] as JsonArray : null,
                        part.BaseFields[field.Key] as JsonArray,
                        bringBackTemplates?.GetValueOrDefault(field.Key));
                    if (!JsonNode.DeepEquals(result, before[field.Key]))
                    {
                        after[field.Key] = result;
                        changed.Add(field.Key);
                    }
                }
                if (changed.Count > 0)
                {
                    current[locale] = after;
                    Note(locale, before, changed, []);
                    pending[locale] = pending[locale] with { Restored = (JsonObject)after.DeepClone() };
                }
            }
        }
        void CarryFrom(string sourceLocale, IEnumerable<string> toLocales)
        {
            var sourceBase = baseFields[sourceLocale];
            var sourceCurrent = current[sourceLocale];
            var different = fields.Where(f => !Untouched(sourceLocale, f) &&
                HasDifference(ctx.Schema, f, sourceBase[f.Key] as JsonArray, sourceCurrent[f.Key] as JsonArray)).ToList();
            foreach (var locale in different.Count > 0 ? toLocales : [])
            {
                var before = current[locale];
                var after = (JsonObject)before.DeepClone();
                var changed = new List<string>();
                var lostFields = new List<string>();
                foreach (var field in different)
                {
                    var oldList = sourceBase[field.Key] as JsonArray;
                    var newList = sourceCurrent[field.Key] as JsonArray;
                    var carried = MatchedLists.Carry(ctx.Schema, field, MatchedContext.Entry, oldList, newList, before[field.Key] as JsonArray);
                    if (!carried.Changed)
                    {
                        continue;
                    }
                    after[field.Key] = carried.List;
                    changed.Add(field.Key);
                    if (carried.OtherLostTexts)
                    {
                        lostFields.Add(field.Key);
                    }
                }
                if (changed.Count > 0)
                {
                    current[locale] = after;
                    Note(locale, before, changed, lostFields);
                }
            }
        }
        // Differences carry in the site's order: each existing draft's, then each entering draft's. An untouched
        // never-published list carries nothing and only receives.
        foreach (var source in existingSet.Concat(enteringSet).Distinct(StringComparer.Ordinal))
        {
            CarryFrom(source, targets.Where(l => l != source).ToList());
        }
        void AlignTo(string locale, string source, IReadOnlyCollection<FieldSchema> onlyFields)
        {
            var before = current[locale];
            var after = (JsonObject)before.DeepClone();
            var changed = new List<string>();
            var lostFields = new List<string>();
            foreach (var field in onlyFields)
            {
                var oldList = baseFields[locale][field.Key] as JsonArray;
                var newList = current[source][field.Key] as JsonArray;
                if (!HasDifference(ctx.Schema, field, oldList, newList))
                {
                    continue;
                }
                var carried = MatchedLists.Carry(ctx.Schema, field, MatchedContext.Entry, oldList, newList, before[field.Key] as JsonArray);
                if (!carried.Changed)
                {
                    continue;
                }
                after[field.Key] = carried.List;
                changed.Add(field.Key);
                if (carried.OtherLostTexts)
                {
                    lostFields.Add(field.Key);
                }
            }
            if (changed.Count > 0)
            {
                current[locale] = after;
                Note(locale, before, changed, lostFields);
            }
        }
        // Last, each untouched list takes the items of the first language in the changeset whose list is not untouched,
        // or of a live one. Lists that differ only because their published versions differ stay different.
        foreach (var field in fields)
        {
            var source = existingSet.Concat(enteringSet).FirstOrDefault(l => !Untouched(l, field))
                ?? targets.FirstOrDefault(l => loaded.Variant(l) is { Draft: null, Published: not null });
            foreach (var locale in enteringSet.Where(l => source is not null && l != source && Untouched(l, field)))
            {
                AlignTo(locale, source!, [field]);
            }
        }
        // Shared values and order that the changeset's drafts replaced in entering drafts are warned and kept in
        // a checkpoint.
        foreach (var write in pending.Values.ToList())
        {
            if (!enteringSet.Contains(write.Locale))
            {
                continue;
            }
            foreach (var field in fields)
            {
                var lost = MatchedLists.ChangedInvariantKeys(ctx.Schema, field, MatchedContext.Entry,
                    write.Before[field.Key] as JsonArray, write.After[field.Key] as JsonArray);
                var own = MatchedLists.ChangedInvariantKeys(ctx.Schema, field, MatchedContext.Entry,
                    baseFields[write.Locale][field.Key] as JsonArray, write.Before[field.Key] as JsonArray);
                foreach (var item in lost.Where(k => own.Contains(k, StringComparer.Ordinal)))
                {
                    if (!write.LostItems.Contains((field.Key, item)))
                    {
                        write.LostItems.Add((field.Key, item));
                    }
                }
            }
        }
        var writes = pending.Values.OrderBy(w => Order(w.Locale)).ThenBy(w => w.Locale, StringComparer.Ordinal).ToList();
        var updated = loaded;
        foreach (var write in writes)
        {
            var draft = write.Part.Draft
                ?? Forking.Fork(ctx, write.Part, Forking.FromPublished, write.Part.Part.PublishedRevision, out _).Draft!;
            var changed = write.Part.Schema.ChangedFields(write.After, write.Part.BaseFields);
            updated = updated.WithPart(write.Part with { Draft = draft with { Data = write.After, ChangedFields = changed } });
        }
        return new EnteringPlan(updated, writes);
    }

    /// <summary>
    /// Notes the warnings of a reconciliation plan: texts lost, and shared values or order replaced by the
    /// changeset's drafts, naming the item.
    /// </summary>
    public static void WarnLost(OperationContext ctx, IEnumerable<ReconcileWrite> writes)
    {
        foreach (var write in writes)
        {
            foreach (var fieldKey in write.LostFields)
            {
                ctx.Warn(new WriteWarning("textsLost", "/fields/" + fieldKey,
                    $"Carrying the matched list '{fieldKey}' into '{write.Locale}' removed or replaced texts that had been written there; they are kept in {Where(write.Part)}.") { Locales = [write.Locale] });
            }
            foreach (var (fieldKey, item) in write.LostItems)
            {
                ctx.Warn(new WriteWarning("textsLost", "/fields/" + fieldKey,
                    $"Carrying the changeset's matched list '{fieldKey}' into '{write.Locale}' replaced the shared value or order of item '{item}'; it is kept in {Where(write.Part)}.") { Locales = [write.Locale] });
            }
        }
    }

    /// <summary>
    /// Saves a reconciliation plan: checks rights and leases for every language it writes, notes its warnings, and
    /// saves each changed draft with a checkpoint when texts, shared values or order were lost.
    /// </summary>
    public static async ValueTask<(LoadedEntry Loaded, IReadOnlyList<OtherLocale> OtherLocales)> SaveEnteringAsync(
        OperationContext ctx, ResolvedTarget target, EnteringPlan plan, long revision, Guid? parentId, CancellationToken ct)
    {
        var loaded = plan.Loaded;
        if (plan.Writes.Count == 0)
        {
            return (loaded, []);
        }
        var writes = plan.Writes;
        var writeLocales = writes.Select(w => w.Locale).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        await RequireRightsAsync(ctx, loaded, writeLocales,
            l => [.. writes.Where(w => w.Locale == l).SelectMany(w => w.ChangedFields).Distinct(StringComparer.Ordinal)], ct).ConfigureAwait(false);
        foreach (var locale in writeLocales)
        {
            await EditLeases.CheckWriteAsync(ctx, loaded.Entry.Id, locale, target.Layer, ct,
                writes.Where(w => w.Locale == locale).SelectMany(w => w.ChangedFields).Distinct(StringComparer.Ordinal).ToList()).ConfigureAwait(false);
        }
        WarnLost(ctx, writes);
        var otherLocales = new List<OtherLocale>();
        foreach (var write in writes)
        {
            if (ComponentKeys.FindDuplicate(ctx.Schema, loaded.Type.Variant, write.After) is { } duplicate)
            {
                throw Fail.Validation(ValidationReason.FieldInvalid, "A field value is invalid",
                    $"Carrying the matched list into '{write.Locale}' would use the key '{duplicate.Key}' more than once in that language's draft.",
                    "Give the item another key, or remove the item in that language that holds it.",
                    [new ProblemError(duplicate.Pointer, "fieldInvalid", $"The key '{duplicate.Key}' is already used in '{write.Locale}'")]);
            }
            EntryWrites.CheckFieldWrites(ctx, loaded.Type, write.Restored ?? write.Before, write.After, write.ChangedFields);
            var part = write.Part;
            var checkpointPart = part;
            var carriedOnly = part.Draft is { ChangedFields.Count: > 0 } ? part.Draft.CarriedOnly : true;
            if (part.Draft is null)
            {
                part = Forking.Fork(ctx, part, Forking.FromPublished, revision, out _);
            }
            var saved = await DraftCompletion.SavePartAsync(ctx, target, parentId, revision, new DraftCompletion.PartWrite(
                part, write.After, write.ChangedFields, write.ChangedFields)
            {
                RowFields = write.ChangedFields,
                CheckpointBeforeRemoval = write.LostFields.Count > 0 || write.LostItems.Count > 0,
                CheckpointPart = checkpointPart,
                CarriedOnly = carriedOnly,
            }, ct).ConfigureAwait(false);
            loaded = loaded.WithPart(saved);
            otherLocales.Add(new OtherLocale(write.Locale, revision, saved.Draft?.ChangedFields ?? []));
        }
        return (loaded, otherLocales);
    }

    /// <summary>
    /// Plans and saves the reconciliation of languages entering a changeset: every entering language is reconciled
    /// with the languages already in the changeset, as <see cref="PlanEnteringAsync"/> plans it.
    /// </summary>
    public static async ValueTask<(LoadedEntry Loaded, IReadOnlyList<OtherLocale> OtherLocales)> ReconcileEnteringAsync(
        OperationContext ctx, ResolvedTarget target, LoadedEntry loaded, IReadOnlyList<string> entering, IReadOnlyList<string> existing,
        long revision, Guid? parentId, CancellationToken ct,
        IReadOnlyDictionary<string, Dictionary<string, JsonObject>>? bringBack = null,
        IReadOnlyDictionary<string, JsonArray>? bringBackTemplates = null,
        IReadOnlyDictionary<string, HashSet<string>>? removedByShared = null)
    {
        var plan = await PlanEnteringAsync(ctx, target, loaded, entering, existing, ct,
            bringBack: bringBack, bringBackTemplates: bringBackTemplates, removedByShared: removedByShared).ConfigureAwait(false);
        return await SaveEnteringAsync(ctx, target, plan, revision, parentId, ct).ConfigureAwait(false);
    }

    /// <summary>The list a language's draft was based on: its published version, its last one, or for a never-published language a live language's published version, or empty when none is live.</summary>
    internal static JsonObject BaseFieldsFor(OperationContext ctx, LoadedEntry loaded, PartState part)
    {
        if (part.Published is not null || part.LastPublished is not null)
        {
            return part.BaseFields;
        }
        return EntryLoader.LiveLanguage(ctx.Schema, loaded.Entry, loaded.Variants) is { Published: { } live }
            ? part.Schema.Upgrade(live.Data)
            : part.BaseFields;
    }

    /// <summary>
    /// The id of the version a matched list was edited from: the base the draft stored when it changed the field,
    /// else the part's own base (for a never-published language, the live language's). Null when nothing was live
    /// when the draft changed it.
    /// </summary>
    internal static JsonNode? StoredBaseOf(PartState part, string field) =>
        part.Draft is { } draft && draft.ChangedFields.Contains(field) && draft.Bases.TryGetPropertyValue(field, out var stored)
            ? stored?.DeepClone()
            : part.BaseOf(field);

    /// <summary>
    /// The matched lists each part's draft was edited from, by locale: a changed field's stored base version when
    /// it differs from the part's own base, else <see cref="BaseFieldsFor"/>. A published language whose list was taken
    /// from another language has that version's items with its own texts. The stored versions that aren't loaded already
    /// are read once, in one call.
    /// </summary>
    internal static async ValueTask<Dictionary<string, JsonObject>> BaseFieldsAsync(OperationContext ctx, LoadedEntry loaded,
        IReadOnlyCollection<PartState> parts, IReadOnlyCollection<FieldSchema> fields, CancellationToken ct)
    {
        var stored = new Dictionary<(string Locale, string Field), Guid?>();
        foreach (var part in parts)
        {
            if (part.Draft is not { } draft)
            {
                continue;
            }
            foreach (var field in fields)
            {
                if (draft.ChangedFields.Contains(field.Key) && draft.Bases.TryGetPropertyValue(field.Key, out var storedBase))
                {
                    stored[(part.Locale, field.Key)] = Guid.TryParse((string?)storedBase, out var id) ? id : null;
                }
            }
        }
        var versions = loaded.Variants.Values.Select(p => p.Base).OfType<VersionRow>().ToDictionary(v => v.Id);
        var older = stored.Values.OfType<Guid>().Where(id => !versions.ContainsKey(id)).Distinct().ToList();
        foreach (var version in older.Count > 0 ? await ctx.Content.GetVersionsAsync(older, ct).ConfigureAwait(false) : [])
        {
            versions[version.Id] = version with { Data = ctx.Schema.History.Rekey(loaded.Type, version.Data, version.SchemaHash) };
        }
        var result = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var part in parts)
        {
            var baseFields = BaseFieldsFor(ctx, loaded, part);
            foreach (var field in fields)
            {
                if (stored.TryGetValue((part.Locale, field.Key), out var id) && (part.Base is null || id != part.Base.Id))
                {
                    // Without a version nothing was live when the list was edited, so it took nothing out.
                    var version = id is { } known ? versions.GetValueOrDefault(known) : null;
                    var list = version is null ? [] : part.Schema.Upgrade(version.Data)[field.Key]?.DeepClone() as JsonArray;
                    if (version is not null && version.Locale != part.Locale && part.Base is not null)
                    {
                        // The list was taken from another language: the base has its items, with this language's own texts.
                        var own = baseFields[field.Key] as JsonArray;
                        list = MatchedLists.Carry(ctx.Schema, field, MatchedContext.Entry, own, list, own).List;
                    }
                    baseFields[field.Key] = list;
                }
            }
            result[part.Locale] = baseFields;
        }
        return result;
    }

    /// <summary>
    /// A language's base list with what the languages published after it carried into its shared draft: the list that
    /// draft has when nobody edited it.
    /// </summary>
    internal static JsonArray? WithPublishedCarries(OperationContext ctx, LoadedEntry loaded, PartState part, FieldSchema field, JsonArray? ownBase)
    {
        var own = part.Published ?? part.LastPublished ?? EntryLoader.EntryLocales(ctx.Schema, loaded.Entry)
            .Select(l => loaded.Variant(l)?.Published).FirstOrDefault(p => p is not null);
        var list = ownBase;
        foreach (var other in loaded.Variants.Values
            .Where(p => !p.IsInvariant && p.Locale != part.Locale && own is not null && (p.Published ?? p.LastPublished)?.CreatedAt > own.CreatedAt)
            .OrderBy(p => (p.Published ?? p.LastPublished)!.CreatedAt))
        {
            list = MatchedLists.Carry(ctx.Schema, field, MatchedContext.Entry, ownBase,
                part.Schema.Upgrade((other.Published ?? other.LastPublished)!.Data)[field.Key] as JsonArray, list).List;
        }
        return list;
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

    /// <summary>The warning a publish gives for a carried-only draft whose language is not live then: the language is left out.</summary>
    public static WriteWarning SkippedLanguageWarning(PartState part) =>
        new("languageNotLive", "/fields",
            $"The draft in '{part.Locale}' exists only because a matched list carried changes to it, and '{part.Locale}' is not live at the moment of publishing; the language is left out.");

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
    /// A skipped carried-only draft gives nothing to the shared drafts by itself; the published languages' difference
    /// reaches every language left out. Drafts in other changesets are not read or written. Texts that go are
    /// checkpointed and warned; an edit lease on a language carried to warns <c>leasedBy</c> and never refuses the
    /// publish. Returns the entry with the shared drafts written for a shared-layer publish.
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
        // Each field's list changes from the published parts. A language whose own list changed is rebased onto it;
        // a language whose list didn't change (left out, or published with no change to that field) receives the
        // other languages' changes in its shared draft.
        var diffs = fields.ToDictionary(
            field => field.Key,
            field => published
                .Select(p =>
                {
                    var oldVersion = p.Before.Published ?? p.Before.LastPublished;
                    var oldList = (oldVersion is null ? null : p.Before.Schema.Upgrade(oldVersion.Data))?[field.Key] as JsonArray;
                    var newList = (p.After.Published is null ? null : p.After.Schema.Upgrade(p.After.Published.Data))?[field.Key] as JsonArray;
                    return (Part: p, Old: oldList, New: newList);
                })
                .Where(d => !JsonNode.DeepEquals(d.Old, d.New) &&
                    MatchedLists.Carry(ctx.Schema, field, MatchedContext.Entry, d.Old, d.New, d.Old).Changed)
                .ToList());
        // A language left out is carried to even when this publish takes it down: its shared draft gets the change
        // as a carried-only draft, so it does not bring the language back.
        var candidates = outcome.Before.Variants.Keys.Union(outcome.After.Variants.Keys, StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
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

            foreach (var field in fields)
            {
                var fieldDiffs = diffs[field.Key];
                if (fieldDiffs.Count == 0 || fieldDiffs.Any(d => d.Part.After.Locale == locale))
                {
                    continue;
                }
                foreach (var diff in fieldDiffs)
                {
                    var carried = MatchedLists.Carry(ctx.Schema, field, MatchedContext.Entry, diff.Old, diff.New, afterFields[field.Key] as JsonArray);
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
                    $"Carrying the matched list '{fieldKey}' into '{locale}' after publishing removed or replaced texts that had been written there; they are kept in {Where(sharedPart)}.") { Locales = [locale] });
            }
            await EditLeases.WarnCarryAsync(ctx, outcome.Before.Entry.Id, locale, changed, ct).ConfigureAwait(false);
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
    internal static List<string> AvailableLocales(LoadedEntry loaded, ResolvedTarget target, IReadOnlyList<ChangeRow>? changes, string? excluding = null)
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
    /// it has one, else the first language it has (in its site's order). In a changeset the languages with a draft there
    /// come first, since the others show what is published. Null when the entry has no other language yet.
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
        if (target.Layer is not null && visible.Any(l => loaded.Variant(l)?.Draft is not null))
        {
            visible.RemoveWhere(l => loaded.Variant(l)?.Draft is null);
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
    internal static string Where(PartState? part) =>
        part is { Draft.ChangedFields.Count: 0, Published: not null } ? "the published version"
        : part is { Draft: not null } ? "a checkpoint in the entry's history"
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
