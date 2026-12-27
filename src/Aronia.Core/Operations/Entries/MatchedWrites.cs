using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// Carrying a matched list's change to the entry's other languages (docs/spec/03-content-model.md#components): planning
/// what each language's draft becomes from the pure function, and saving each changed part through
/// <see cref="EntryWrites.SaveDraftAsync"/> with the operation's one revision, its lease, grant and field checks, and a
/// checkpoint when its texts in a removed item or component would be lost.
/// </summary>
internal static class MatchedWrites
{
    /// <summary>One other language whose draft changes because a matched list changed in the language written.</summary>
    internal sealed record LocaleCarry(
        string Locale,
        PartState Part,
        JsonObject Before,
        JsonObject After,
        IReadOnlyList<string> ChangedFields,
        bool LostTexts);

    /// <summary>What carrying changes in the other languages, before any part is saved, and whether the write loses texts in either language.</summary>
    internal sealed record CarryPlan(
        IReadOnlyList<LocaleCarry> Locales,
        bool WriterLostTexts,
        IReadOnlyList<WriteWarning> Warnings)
    {
        public static CarryPlan None { get; } = new([], false, []);
    }

    /// <summary>
    /// Works out what carrying does to the entry's other languages: only for a type with a matched list, and only the
    /// languages the layer written has (a changeset forks a published language, skips one it takes down, and skips one
    /// that exists only in the shared drafts). Reads nothing more than <paramref name="loaded"/> and the entry's changes
    /// the caller already has. <paramref name="changes"/> are the entry's changes in the changeset layer, when there is one.
    /// </summary>
    public static ValueTask<CarryPlan> PlanAsync(OperationContext ctx, LoadedEntry loaded, ResolvedTarget target, string? writerLocale,
        JsonObject writerBefore, JsonObject writerAfter, IReadOnlyList<ChangeRow>? changes, IReadOnlyCollection<string>? onlyFields, CancellationToken ct)
    {
        if (!loaded.Type.HasMatchedList || writerLocale is null || !loaded.Type.HasVariants)
        {
            return ValueTask.FromResult(CarryPlan.None);
        }
        var type = loaded.Type;
        var fields = type.Fields.Where(f => f.IsMatchedList(MatchedContext.Entry) && (onlyFields is null || onlyFields.Contains(f.Key))).ToList();
        if (fields.Count == 0)
        {
            return ValueTask.FromResult(CarryPlan.None);
        }
        var writerLost = false;
        var warnings = new List<WriteWarning>();
        var locales = new List<LocaleCarry>();

        // A changeset that deletes the entry or unpublishes it everywhere takes every language down.
        var layerChanges = target.Layer is { } layer
            ? (changes ?? []).Where(c => c.ChangesetId == layer).ToList()
            : [];
        var allDown = layerChanges.Any(c => c.Kind == ChangeKinds.Delete || (c.Kind == ChangeKinds.Unpublish && c.Locale is null));
        List<string> candidates = allDown
            ? []
            : [.. loaded.Variants.Values
                .Where(p => p.Locale != writerLocale && p.Exists && !layerChanges.Any(c => c.Kind == ChangeKinds.Unpublish && c.Locale == p.Locale))
                .Select(p => p.Locale)
                .Order(StringComparer.Ordinal)];

        // A patch that changes no item and no invariant value carries nothing: probe into the language written itself.
        // The probe also finds texts lost in that language, and warns about items without unique keys, even with no other
        // language to carry to.
        var carries = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            var before = writerBefore[field.Key] as JsonArray ?? [];
            var probe = MatchedLists.Carry(ctx.Schema, field, MatchedContext.Entry, before, writerAfter[field.Key] as JsonArray ?? [], before, "/fields/" + field.Key);
            writerLost |= probe.WriterLostTexts;
            warnings.AddRange(probe.Warnings);
            carries[field.Key] = probe.Changed;
        }
        foreach (var locale in candidates)
        {
            var part = loaded.Variant(locale)!;
            var before = loaded.CurrentFields(locale);
            var after = (JsonObject)before.DeepClone();
            var changed = new List<string>();
            var lost = false;
            foreach (var field in fields)
            {
                if (!carries[field.Key])
                {
                    continue;
                }
                var carried = MatchedLists.Carry(ctx.Schema, field, MatchedContext.Entry,
                    writerBefore[field.Key] as JsonArray, writerAfter[field.Key] as JsonArray, before[field.Key] as JsonArray, "/fields/" + field.Key);
                warnings.AddRange(carried.Warnings);
                writerLost |= carried.WriterLostTexts;
                if (!carried.Changed)
                {
                    continue;
                }
                after[field.Key] = carried.List;
                changed.Add(field.Key);
                lost |= carried.OtherLostTexts;
            }
            if (changed.Count > 0)
            {
                locales.Add(new LocaleCarry(locale, part, before, after, changed, lost));
            }
        }
        return ValueTask.FromResult(new CarryPlan(locales, writerLost, [.. warnings.DistinctBy(w => (w.Code, w.Path, w.Message))]));
    }

    /// <summary>
    /// Saves each changed other language in the write's layer with the operation's one revision: forking a published
    /// language into a changeset from its published version, bumping the part row in the shared draft, checking field
    /// rules and rights, saving the draft (with a checkpoint before texts are removed), and emitting its own
    /// <c>entry.draftSaved</c>. The caller projects the layer once with the returned entry.
    /// </summary>
    public static async ValueTask<(LoadedEntry Loaded, IReadOnlyList<OtherLocale> OtherLocales, IReadOnlyList<WriteWarning> Warnings)> SaveAsync(
        OperationContext ctx, LoadedEntry after, ResolvedTarget target, CarryPlan plan, long revision, Guid? parentId, CancellationToken ct)
    {
        if (plan.Locales.Count == 0)
        {
            return (after, [], plan.Warnings);
        }
        var type = after.Type;
        var entryId = after.Entry.Id;
        var result = new List<OtherLocale>();
        // A grant limited to some languages can edit texts, but a change that alters other languages needs the right to
        // change all of them. Refused whole, naming every language it may not change, before any part is written.
        if (!EntryLimits.Unlimited(ctx))
        {
            var refused = new List<LocaleCarry>();
            foreach (var carry in plan.Locales)
            {
                var place = await EntryLimits.PlaceAsync(ctx, after, [carry.Locale], ct).ConfigureAwait(false);
                if (ctx.Policy.AuthorizeEntries(ctx.Actor, ctx.Operation, ctx.LimitPermissions, [place]) is { } refusal)
                {
                    if (refusal.Code != ProblemCode.Refused || refusal.Reason != "missingPermission")
                    {
                        throw new ProblemException(refusal);
                    }
                    refused.Add(carry);
                }
            }
            if (refused.Count > 0)
            {
                ThrowOtherLanguageRefused(ctx, after, refused);
            }
        }
        var rightsByLocale = new Dictionary<string, FieldRights>(StringComparer.Ordinal);
        var denied = new List<(LocaleCarry Carry, string Field, string Permission)>();
        foreach (var carry in plan.Locales)
        {
            var rights = await FieldRights.ForAsync(ctx, after, carry.Locale, ct).ConfigureAwait(false);
            rightsByLocale[carry.Locale] = rights;
            foreach (var fieldKey in carry.ChangedFields)
            {
                if (type.FindField(fieldKey) is { } field && !EntryWrites.ReadOnly(field) && !rights.CanWrite(field, localized: true))
                {
                    denied.Add((carry, fieldKey, field.MissingPermission(ctx.Actor) ?? field.RequiredPermissions.FirstOrDefault() ?? Access.Permissions.ContentWrite));
                }
            }
        }
        if (denied.Count > 0)
        {
            var carriesDenied = denied.Select(d => d.Carry).Distinct().ToList();
            var localesText = string.Join(", ", carriesDenied.OrderBy(c => c.Locale, StringComparer.Ordinal).Select(c => $"'{c.Locale}'"));
            var fieldKeys = denied.Select(d => d.Field).Distinct(StringComparer.Ordinal).ToList();
            var fieldsText = string.Join("', '", fieldKeys);
            var permission = denied[0].Permission;
            throw Fail.Refused(RefusedReason.MissingPermission,
                $"Changing the matched list{(fieldKeys.Count == 1 ? $" '{fieldsText}'" : "s")} in the entry's {localesText} {(carriesDenied.Count == 1 ? "variant" : "variants")} (carried from the language written) needs the permission '{permission}', which {ctx.Actor.Name ?? ctx.Actor.Id}'s grant doesn't cover there (its limits leave it out).",
                "Change only texts in one language, or ask for a grant that covers every language the entry has.",
                [.. fieldKeys.Select(f => new ProblemError("/fields/" + f, "missingPermission", $"changing the matched list also changes the {localesText} {(carriesDenied.Count == 1 ? "variant" : "variants")}") { Entry = after.Entry.Id })]);
        }
        foreach (var carry in plan.Locales)
        {
            var rights = rightsByLocale[carry.Locale];
            EntryWrites.CheckFieldWrites(ctx, type, carry.Before, carry.After, carry.ChangedFields);
            var part = carry.Part;
            if (target.Layer is not null && part.Draft is null)
            {
                // A published language comes into the changeset from its published version.
                part = Forking.Fork(ctx, part, Forking.FromPublished, revision, out _);
            }
            if (target.Layer is null)
            {
                var bumped = ViewRevisions.Bump(part.Part, carry.ChangedFields, revision, ctx.Now);
                await ctx.Content.UpdatePartAsync(bumped, ct).ConfigureAwait(false);
                part = part with { Part = bumped };
            }
            var draft = await EntryWrites.SaveDraftAsync(ctx, part, carry.After, parentId, revision, ct, carry.ChangedFields, autosave: true, checkpointBeforeRemoval: carry.LostTexts)
                .ConfigureAwait(false);
            var saved = part with { Draft = draft };
            after = after.WithPart(saved);
            EntryWrites.EmitDraftSaved(ctx, entryId, saved, revision, draft?.ChangedFields ?? [], carry.ChangedFields);
            result.Add(new OtherLocale(carry.Locale, revision, draft?.ChangedFields ?? carry.ChangedFields));
        }
        return (after, result, plan.Warnings);
    }

    /// <summary>
    /// The language a new language without <c>from</c> starts its matched items from: the entry's default language when
    /// it has one, else the first language it has (in its site's order). Null when the entry has no other language yet.
    /// </summary>
    public static string? SourceLocale(OperationContext ctx, LoadedEntry loaded, ContentTypeSchema type, string? excluding = null)
    {
        if (!type.HasVariants)
        {
            return null;
        }
        var visible = loaded.Variants.Values.Where(p => p.Exists && p.Locale != excluding).Select(p => p.Locale).ToHashSet(StringComparer.Ordinal);
        if (visible.Count == 0)
        {
            return null;
        }
        var defaultLocale = EntryLoader.DefaultLocale(ctx.Schema, loaded.Entry.SiteId);
        if (visible.Contains(defaultLocale))
        {
            return defaultLocale;
        }
        foreach (var locale in EntryLoader.EntryLocales(ctx.Schema, loaded.Entry))
        {
            if (visible.Contains(locale))
            {
                return locale;
            }
        }
        return visible.Order(StringComparer.Ordinal).First();
    }

    private static void ThrowOtherLanguageRefused(OperationContext ctx, LoadedEntry loaded, IReadOnlyList<LocaleCarry> carries)
    {
        var fields = carries.SelectMany(c => c.ChangedFields).Distinct(StringComparer.Ordinal).ToList();
        var fieldText = string.Join("', '", fields);
        var locales = carries.OrderBy(c => c.Locale, StringComparer.Ordinal).Select(c => $"'{c.Locale}'").ToList();
        var localeText = string.Join(", ", locales);
        var variants = carries.Count == 1 ? "variant" : "variants";
        throw Fail.Refused(RefusedReason.MissingPermission,
            $"Changing the matched list{(fields.Count == 1 ? $" '{fieldText}'" : "s")} also changes the entry's {localeText} {variants}, and none of {ctx.Actor.Name ?? ctx.Actor.Id}'s grants gives the permission there (their limits leave it out).",
            "Change only texts in one language, or ask for a grant that covers every language the entry has.",
            [.. fields.Select(f => new ProblemError("/fields/" + f, "missingPermission", $"changing the matched list also changes the entry's {localeText} {variants}") { Entry = loaded.Entry.Id })]);
    }
}
