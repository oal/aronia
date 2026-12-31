using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Json;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// The rules and writes every change to published state shares (publish, unpublish, delete): which documents an entry
/// has, the required-reference rules in both directions, and the projection of published documents (routes are
/// <see cref="Routing"/>'s). They work
/// on the entry's state after the change, computed before anything is written, so validation sees the future
/// published state (<see cref="FutureState"/>), which also holds every other entry the same publish changes.
/// </summary>
internal static class Publishing
{
    /// <summary>Where an entry can have published documents: each locale of its site, or of every site for a shared entry.</summary>
    public static IReadOnlyList<DocumentKey> DocumentKeys(ContentSchema schema, EntryRow entry) =>
        [.. EntryLoader.EntryLocales(schema, entry).Select(l => new DocumentKey(entry.SiteId, l))];

    /// <summary>The documents an entry has in a state: one per locale where it is live.</summary>
    public static IReadOnlyList<DocumentKey> LiveKeys(ContentSchema schema, LoadedEntry entry) =>
        [.. DocumentKeys(schema, entry.Entry).Where(k => entry.IsLive(k.Locale))];

    /// <summary>The stored published values of an entry in a locale: the invariant part's and the locale's variant's.</summary>
    public static JsonObject PublishedValues(LoadedEntry entry, string locale)
    {
        var combined = (JsonObject?)entry.Invariant.Published?.Data.DeepClone() ?? [];
        if (entry.Type.HasVariants && entry.Variant(locale)?.Published is { } variant)
        {
            foreach (var (key, value) in variant.Data)
            {
                combined[key] = value?.DeepClone();
            }
        }
        return combined;
    }

    /// <summary>Whether an entry with documents <paramref name="docs"/> is served in a site and locale through the fallback chain.</summary>
    public static bool IsLiveIn(IEnumerable<DocumentKey>? docs, string? siteId, IReadOnlyList<string> chain) =>
        docs?.Any(d => (siteId is null || d.SiteId is null || d.SiteId == siteId) && chain.Contains(d.Locale)) == true;

    /// <summary>
    /// Every field of the entry's published values in a locale, in the type's shape and order, as <see cref="ValueWalker.Fields"/> finds them,
    /// each read where it is stored: a long text isn't copied to be looked through. A top-level site's parent has only its own field for sure.
    /// Read-only.
    /// </summary>
    private static IEnumerable<FieldSite> PublishedSites(ContentSchema schema, LoadedEntry entry, string locale)
    {
        var invariant = entry.Invariant.Published?.Data;
        var variant = entry.Type.HasVariants ? entry.Variant(locale)?.Published?.Data : null;
        return entry.Type.Fields.SelectMany(field => ValueWalker.Fields(schema, new ValueWalker.OneField(field), Holding(field)));

        // What <see cref="PublishedValues"/> gives the type's Upgrade for the field: the variant's value before the invariant part's, under each key in turn.
        JsonObject Holding(FieldSchema field)
        {
            foreach (var name in field.ReadKeys)
            {
                var stored = variant?.ContainsKey(name) == true ? variant : invariant?.ContainsKey(name) == true ? invariant : null;
                if (stored is null)
                {
                    continue;
                }
                var value = stored[name];
                var upgraded = field.UpgradeValue(value);
                return !ReferenceEquals(upgraded, value) ? new JsonObject { [field.Key] = upgraded }
                    : name == field.Key ? stored
                    : new JsonObject { [field.Key] = value?.DeepClone() };
            }
            return new JsonObject { [field.Key] = field.CreateDefault() };
        }
    }

    /// <summary>
    /// The references of the content an entry will be live with, by where it will be, all found in one walk of each document.
    /// </summary>
    /// <param name="Required">Those the required rules hold to.</param>
    /// <param name="TargetLanguage">Those in fields marked <c>[RequiresTargetLanguage]</c>.</param>
    /// <param name="Optional">Those that may lead nowhere, which <see cref="WarnReferencesNotLiveAsync"/> tells of.</param>
    /// <param name="Targets">Every entry a document refers to, once each, in the order they are met: what its row's <c>ref_ids</c> hold.</param>
    internal sealed record EntryReferences(
        IReadOnlyList<(DocumentKey Key, ReferenceOccurrence Ref)> Required,
        IReadOnlyList<(DocumentKey Key, ReferenceOccurrence Ref)> TargetLanguage,
        IReadOnlyDictionary<DocumentKey, IReadOnlyList<ReferenceOccurrence>> Optional,
        IReadOnlyDictionary<DocumentKey, IReadOnlyList<Guid>> Targets);

    /// <summary>The references of the content an entry will be live with, in <paramref name="live"/>'s documents.</summary>
    public static EntryReferences References(OperationContext ctx, LoadedEntry after, IReadOnlyList<DocumentKey> live) => ReferencesIn(ctx, after.ToLookThrough(), live);

    /// <summary><see cref="References"/> of an entry the caller copied to be looked through (<see cref="LoadedEntry.ToLookThrough"/>).</summary>
    public static EntryReferences ReferencesIn(OperationContext ctx, LoadedEntry after, IReadOnlyList<DocumentKey> live)
    {
        var required = new List<(DocumentKey Key, ReferenceOccurrence Ref)>();
        var targetLanguage = new List<(DocumentKey Key, ReferenceOccurrence Ref)>();
        var optional = new Dictionary<DocumentKey, IReadOnlyList<ReferenceOccurrence>>();
        var targets = new Dictionary<DocumentKey, IReadOnlyList<Guid>>();
        foreach (var key in live)
        {
            // A manual redirect's target is a reference like a required field's while it isn't gone (410 has no target).
            var redirectTarget = after.Type.IsRedirect && RedirectRules.TargetRequired(after.Type.UpgradeTaking(PublishedValues(after, key.Locale)));
            var retired = new HashSet<string>(StringComparer.Ordinal);
            var loose = new List<ReferenceOccurrence>();
            var ids = new List<Guid>();
            var seen = new HashSet<Guid>();
            foreach (var reference in ValueWalker.References(PublishedSites(ctx.Schema, after, key.Locale).Select(Noted)))
            {
                if (seen.Add(reference.Target))
                {
                    ids.Add(reference.Target);
                }
                if (reference.Required || (redirectTarget && RedirectRules.IsTargetReference(reference)))
                {
                    required.Add((key, reference));
                }
                if (reference.RequiresTargetLanguage)
                {
                    targetLanguage.Add((key, reference));
                }
                if (!reference.Required && reference.Target != after.Entry.Id && !retired.Contains(reference.Path) &&
                    !(after.Type.IsRedirect && RedirectRules.IsTargetReference(reference)))
                {
                    loose.Add(reference);
                }
            }
            optional[key] = loose;
            targets[key] = ids;

            FieldSite Noted(FieldSite site)
            {
                if (site.Retired)
                {
                    retired.Add(site.Path);
                }
                return site;
            }
        }
        return new EntryReferences(required, targetLanguage, optional, targets);
    }

    /// <summary>The required references of the content an entry will be live with, by where it will be.</summary>
    public static IReadOnlyList<(DocumentKey Key, ReferenceOccurrence Ref)> RequiredReferences(OperationContext ctx, LoadedEntry after, IReadOnlyList<DocumentKey> live) =>
        References(ctx, after, live).Required;

    /// <summary>
    /// Required means required in published content too: in every locale where the entry will be live, each required
    /// reference must point to an entry that will be live in that locale's fallback chain.
    /// </summary>
    public static async ValueTask CheckRequiredReferencesAsync(OperationContext ctx, FutureState state, LoadedEntry after, IReadOnlyList<(DocumentKey Key, ReferenceOccurrence Ref)> required,
        CancellationToken ct)
    {
        var type = after.Type;
        var live = state.LiveKeys(after);
        if (type.IsRedirect && live.Count > 0)
        {
            // A manual redirect's `to` is checked in the locale its from-path is among, not each document's locale.
            live = Routing.RedirectLocale(ctx.Schema, after) is { } redirectLocale ? [live[0] with { Locale = redirectLocale }] : [];
            required = RequiredReferences(ctx, after, live);
        }
        if (required.Count == 0)
        {
            return;
        }

        var targets = required.Select(r => r.Ref.Target).Where(id => id != after.Entry.Id).Distinct().ToList();
        var docs = await state.LiveDocumentsAsync(targets, ct).ConfigureAwait(false);
        var missing = required
            .Where(r =>
            {
                var chain = EntryLoader.FallbackChain(ctx.Schema, r.Key.SiteId, r.Key.Locale);
                var targetDocs = r.Ref.Target == after.Entry.Id ? live : docs.GetValueOrDefault(r.Ref.Target);
                return !IsLiveIn(targetDocs, r.Key.SiteId, chain);
            })
            .ToList();
        if (missing.Count == 0)
        {
            return;
        }

        var first = missing[0].Ref;
        throw Fail.Validation(ValidationReason.RequiredRefNotLive, "The entry can't be published",
            string.Join(" ", missing.Select(m => $"'{m.Ref.Path}' of '{after.Entry.Id}' requires '{m.Ref.Target}', which isn't live in '{m.Key.Locale}'.").Distinct()),
            "Publish the referenced entries first (in the locale or its fallbacks), or point the references elsewhere.",
            [.. missing.Select(m => new ProblemError(m.Ref.Pointer, "requiredRefNotLive", $"'{m.Ref.Path}' points to '{m.Ref.Target}', which isn't live in '{m.Key.Locale}'") { Target = m.Ref.Target, Locale = m.Key.Locale })],
            new ProblemFix("entries.publish", new JsonObject { ["entry"] = first.Target.ToString() }));
    }

    /// <summary>
    /// The references of the published parts that will lead nowhere (<c>refNotLive</c>): optional ones, whose target won't be live in
    /// this state where the part will be. Readers get no value for them, so whoever publishes is told; required ones are refused
    /// (<see cref="CheckRequiredReferencesAsync"/>). A part published in no locale yet, and entries of sites the actor doesn't read, are left out.
    /// </summary>
    /// <param name="at">When a changeset publishes: a target whose end time has passed by then isn't live.</param>
    public static async ValueTask WarnReferencesNotLiveAsync(OperationContext ctx, FutureState state, IReadOnlyList<EntryOutcome> outcomes, CancellationToken ct,
        DateTimeOffset? at = null)
    {
        var found = new List<(EntryOutcome Outcome, DocumentKey Key, ReferenceOccurrence Ref)>();
        foreach (var outcome in outcomes.Where(o => o.Plan.Publish.Count > 0 && ctx.Actor.ReadsSite(o.After.Entry.SiteId)))
        {
            var after = outcome.After;
            var published = outcome.Plan.Publish.Select(p => p.IsInvariant ? null : p.Locale).ToHashSet();
            foreach (var key in state.LiveKeys(after).Where(k => published.Contains(null) || published.Contains(k.Locale)))
            {
                // Validation found them, unless it judged another moment, when this document wasn't live.
                var optional = outcome.References?.Optional.GetValueOrDefault(key) ?? References(ctx, after, [key]).Optional[key];
                found.AddRange(optional
                    .Where(r => published.Contains(after.Type.HasVariants && after.Type.FindField(EntryWrites.TopField(r.Path))!.Localized ? key.Locale : null))
                    .Select(r => (outcome, key, r)));
            }
        }
        if (found.Count == 0)
        {
            return;
        }
        var docs = await state.LiveDocumentsAsync([.. found.Select(f => f.Ref.Target).Distinct()], ct).ConfigureAwait(false);
        // The documents came with their end times: this reads nothing more.
        var ends = new Dictionary<(Guid Target, string Locale), DateTimeOffset>();
        if (at is { } moment)
        {
            foreach (var (target, locale) in found.SelectMany(f => EntryLoader.FallbackChain(ctx.Schema, f.Key.SiteId, f.Key.Locale).Select(l => (f.Ref.Target, l))).Distinct())
            {
                if (await state.EffectivePublishUntilAsync(target, locale, ct).ConfigureAwait(false) is { } end && end <= moment)
                {
                    ends[(target, locale)] = end;
                }
            }
        }
        var missing = found
            .Where(f => !IsLiveIn([.. (docs.GetValueOrDefault(f.Ref.Target) ?? []).Where(k => !ends.ContainsKey((f.Ref.Target, k.Locale)))], f.Key.SiteId, EntryLoader.FallbackChain(ctx.Schema, f.Key.SiteId, f.Key.Locale)))
            .GroupBy(f => (f.Outcome.After.Entry.Id, f.Ref.Pointer, f.Ref.Target))
            .Select(g =>
            {
                var reference = g.First().Ref;
                IReadOnlyList<string> locales = [.. g.Select(f => f.Key.Locale).Distinct()];
                var ended = ends.Where(e => e.Key.Target == g.Key.Target).Select(e => (DateTimeOffset?)e.Value).Max();
                return new WriteWarning("refNotLive", reference.Pointer,
                    $"'{reference.Path}' of '{g.Key.Id}' points to '{g.Key.Target}', which won't be live in {string.Join(", ", locales.Select(l => $"'{l}'"))}, so readers won't get it there. {(ended is { } time ? $"Its end time, {time.UtcDateTime:O}, has passed by then: change that, or the field." : "Publish it too, or change the field.")}")
                {
                    Entry = g.Key.Id,
                    Target = g.Key.Target,
                    Locales = locales,
                };
            });
        foreach (var warning in Plans.PlanExecutor.CapWarnings([.. missing]))
        {
            ctx.Warn(warning);
        }
    }

    /// <summary>The field of a picture's type that its description is in, as pages get it (an asset stub's <c>alt</c>).</summary>
    private const string PictureText = "alt";

    /// <summary>The field of a picture's type that marks it as only decoration, so it needs no description.</summary>
    private const string PictureDecorative = "decorative";

    /// <summary>
    /// The pictures the published parts show that have no description for people who can't see them (<c>pictureWithoutText</c>), as they
    /// will be read where the part will be live. A reminder: nothing is refused for it. It is for whoever decides, so only a dry run and
    /// a validation say it. A use with a text of its own beside the picture (<see cref="HasOwnText"/>) needs none, and one whose picture
    /// won't be live is <c>refNotLive</c>'s to say. Pictures that were live in the entry before aren't told of again.
    /// </summary>
    public static async ValueTask WarnPicturesWithoutTextAsync(OperationContext ctx, FutureState state, IReadOnlyList<EntryOutcome> outcomes, CancellationToken ct)
    {
        if (!ctx.DryRun && ctx.Operation.Metadata.Effect != Effect.Read)
        {
            return;
        }
        var shown = new List<(Guid Entry, DocumentKey Key, ReferenceOccurrence Ref)>();
        var newlyLive = outcomes.Where(o => LiveKeys(ctx.Schema, o.Before).Count == 0).Select(o => o.After.Entry.Id).ToHashSet();
        foreach (var outcome in outcomes.Where(o => o.Plan.Publish.Count > 0 && ctx.Actor.ReadsSite(o.After.Entry.SiteId)))
        {
            var after = outcome.After;
            var published = outcome.Plan.Publish.Select(p => p.IsInvariant ? null : p.Locale).ToHashSet();
            var liveBefore = LiveKeys(ctx.Schema, outcome.Before);
            foreach (var key in state.LiveKeys(after).Where(k => published.Contains(null) || published.Contains(k.Locale)))
            {
                // What the page showed there before was told of then.
                var before = liveBefore.Contains(key)
                    ? ValueWalker.References(ctx.Schema, after.Type, after.Type.UpgradeTaking(PublishedValues(outcome.Before, key.Locale))).Select(r => r.Target).Where(t => !newlyLive.Contains(t)).ToHashSet()
                    : [];
                shown.AddRange(ValueWalker.Fields(ctx.Schema, after.Type, after.Type.UpgradeTaking(PublishedValues(after, key.Locale)))
                    .Where(site => !site.Retired && site.Field.Kind is FieldKind.Asset or FieldKind.Refs && !HasOwnText(site))
                    .SelectMany(ValueWalker.References)
                    .Where(r => !before.Contains(r.Target) && r.TargetType is { } type && HasPictureText(ctx.Schema.FindTypeOrAlias(type)))
                    .Select(r => (after.Entry.Id, key, r)));
            }
        }
        if (shown.Count == 0)
        {
            return;
        }
        var without = new HashSet<(DocumentKey Key, Guid Picture)>();
        foreach (var group in shown.GroupBy(s => s.Key))
        {
            var chain = EntryLoader.FallbackChain(ctx.Schema, group.Key.SiteId, group.Key.Locale);
            var pictures = group.Select(s => s.Ref.Target).Distinct().ToList();
            foreach (var picture in pictures.Select(state.Get).OfType<LoadedEntry>())
            {
                var live = state.LiveKeys(picture);
                if (chain.FirstOrDefault(l => IsLiveIn(live, group.Key.SiteId, [l])) is { } locale && IsBlank(picture.PublishedFieldValue(locale, PictureText)))
                {
                    var values = picture.Type.Upgrade(PublishedValues(picture, locale));
                    if (!IsDecorative(values) && IsBlank(values[PictureText]))
                    {
                        without.Add((group.Key, picture.Entry.Id));
                    }
                }
            }
            var stored = pictures.Where(id => !state.Contains(id)).ToList();
            if (stored.Count > 0)
            {
                foreach (var row in await ctx.Content.GetReferencedAsync(group.Key.SiteId, chain, stored, [], ct).ConfigureAwait(false))
                {
                    if (row.DocumentJson is { } json)
                    {
                        var fields = StoredJson.Parse(json)?["fields"];
                        if (!IsDecorative(fields) && IsBlank(fields?[PictureText]))
                        {
                            without.Add((group.Key, row.Id));
                        }
                    }
                }
            }
        }
        var warnings = shown.Where(s => without.Contains((s.Key, s.Ref.Target)))
            .GroupBy(s => (s.Entry, s.Ref.Pointer, s.Ref.Target))
            .Select(g =>
            {
                IReadOnlyList<string> locales = [.. g.Select(s => s.Key.Locale).Distinct()];
                return new WriteWarning("pictureWithoutText", g.Key.Pointer,
                    $"The picture '{g.Key.Target}' in '{g.First().Ref.Path}' of '{g.Key.Entry}' has no '{PictureText}' in {string.Join(", ", locales.Select(l => $"'{l}'"))}: people who can't see it aren't told what it shows. Describe it, unless it is only decoration.")
                {
                    Entry = g.Key.Entry,
                    Target = g.Key.Target,
                    Locales = locales,
                };
            });
        foreach (var warning in Plans.PlanExecutor.CapWarnings([.. warnings]))
        {
            ctx.Warn(warning);
        }

        static bool IsBlank(JsonNode? value) => value is not JsonValue text || !text.TryGetValue<string>(out var words) || string.IsNullOrWhiteSpace(words);
        static bool IsDecorative(JsonNode? fields) => fields?[PictureDecorative] is JsonValue flag && flag.TryGetValue<bool>(out var isDecorative) && isDecorative;
    }

    private static bool HasPictureText(ContentTypeSchema? type) =>
        type?.Manifest.AssetKind == "image" && type.Fields.Any(f => f.Key == PictureText && f.Kind == FieldKind.Text && !f.Retired);

    /// <summary>
    /// Whether the place a picture is used in has a text of its own for it: beside the field <c>hero</c>, a text in <c>heroAlt</c>,
    /// <c>heroAltText</c>, <c>alt</c> or <c>altText</c>.
    /// </summary>
    private static bool HasOwnText(FieldSite picture)
    {
        string[] names = [picture.Field.Key + "Alt", picture.Field.Key + "AltText", "alt", "altText"];
        return picture.Parent.Any(p => names.Contains(p.Key, StringComparer.OrdinalIgnoreCase) && p.Value is JsonValue value &&
            value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text));
    }

    /// <summary>
    /// A reference marked <c>[RequiresTargetLanguage]</c> requires each target to have a variant in every language the entry
    /// will be live in. The variant needn't be live, and a fallback language doesn't count. What exists is judged in the
    /// layer that is published: published state, shared drafts, and for a changeset also the variants it adds. A target
    /// whose type has no localized fields passes; a deleted target is treated as a reference to a deleted entry, which
    /// reads as absent.
    /// </summary>
    public static void CheckTargetLanguages(OperationContext ctx, FutureState state, LoadedEntry after,
        IReadOnlyList<(DocumentKey Key, ReferenceOccurrence Ref)> marked, Guid? layer)
    {
        var missing = new List<(string Locale, ReferenceOccurrence Ref, Guid? CreatedIn, bool SiteLacksLanguage)>();
        foreach (var (key, reference) in marked)
        {
            if (state.TargetVariants(reference.Target, layer) is not { } target ||
                ctx.Schema.FindTypeOrAlias(target.Type) is not { HasVariants: true } ||
                target.Locales.Contains(key.Locale, StringComparer.Ordinal))
            {
                continue;
            }
            var siteLacksLanguage = target.SiteId is { } siteId && ctx.Schema.FindSite(siteId) is { } site &&
                !site.Locales.Contains(key.Locale, StringComparer.Ordinal);
            missing.Add((key.Locale, reference, target.CreatedIn, siteLacksLanguage));
        }
        if (missing.Count == 0)
        {
            return;
        }
        var first = missing[0];
        var impossible = missing.FindIndex(m => m.SiteLacksLanguage);
        var hint = impossible < 0
            ? "Add the language to the referenced entry with entries.addLocale. The variant doesn't have to be published."
            : $"The referenced entry's site doesn't have the '{missing[impossible].Locale}' language. Point the reference to another entry.";
        var fixInput = new JsonObject { ["entry"] = first.Ref.Target.ToString(), ["locale"] = first.Locale };
        if (impossible < 0 && layer is { } changeset && first.CreatedIn == changeset)
        {
            fixInput["changeset"] = changeset.ToString();
        }
        ProblemFix? fix = impossible < 0 ? new ProblemFix("entries.addLocale", fixInput) : null;
        throw Fail.Validation(ValidationReason.TargetLanguageMissing, "The entry can't be published",
            string.Join(" ", missing.Select(m => $"'{m.Ref.Path}' of '{after.Entry.Id}' points to '{m.Ref.Target}', which has no '{m.Locale}' variant.")),
            hint,
            [.. missing.Select(m => new ProblemError(m.Ref.Pointer, "targetLanguageMissing",
                $"'{m.Ref.Path}' points to '{m.Ref.Target}', which has no '{m.Locale}' variant")
            {
                Entry = after.Entry.Id,
                Locale = m.Locale,
                Target = m.Ref.Target,
            })],
            fix);
    }

    /// <summary>
    /// A required reference's target must be readable by everyone who can read the referrer (docs/spec/09-security.md#visibility-m20):
    /// in this state, the referrer's effective visibility implies the target's. Checked both ways: the entry's own
    /// required references, and, when its effective visibility narrows, the required references published content holds
    /// to it. Optional references stay <c>null</c> for readers who can't see the target.
    /// </summary>
    public static async ValueTask CheckReferenceVisibilityAsync(OperationContext ctx, FutureState state, LoadedEntry before, LoadedEntry after,
        IReadOnlyList<(DocumentKey Key, ReferenceOccurrence Ref)> required, CancellationToken ct)
    {
        var live = state.LiveKeys(after);
        if (live.Count == 0)
        {
            return;
        }
        var type = after.Type;
        var own = await state.EffectiveVisibilityAsync(after.Entry.Id, ct).ConfigureAwait(false);
        var problems = new List<(string Pointer, string Message, Guid Target, VisibilityRule Needs)>();
        var targets = required.Select(r => r.Ref)
            .Where(r => r.Target != after.Entry.Id)
            .DistinctBy(r => (r.Pointer, r.Target))
            .ToList();
        await state.PrefetchEffectiveAsync(targets.Select(r => r.Target), ct).ConfigureAwait(false);
        foreach (var reference in targets)
        {
            var target = await state.EffectiveVisibilityAsync(reference.Target, ct).ConfigureAwait(false);
            if (!own.Implies(target))
            {
                problems.Add((reference.Pointer, $"'{reference.Path}' requires '{reference.Target}', which fewer readers may read ({target.Describe()}) than '{after.Entry.Id}' ({own.Describe()})",
                    reference.Target, target));
            }
        }
        // The other direction, only when this entry's effective visibility narrows (or it is new to its readers).
        var was = VisibilityRule.Parse(before.Entry.EffectiveVisibility);
        if (!was.Implies(own))
        {
            var referrers = await state.RequiredReferrersAsync([after.Entry.Id], ct).ConfigureAwait(false);
            await state.PrefetchEffectiveAsync(referrers.Select(r => r.FromEntryId), ct).ConfigureAwait(false);
            foreach (var row in referrers)
            {
                var referrer = await state.EffectiveVisibilityAsync(row.FromEntryId, ct).ConfigureAwait(false);
                if (!referrer.Implies(own))
                {
                    problems.Add(($"/referrers/{problems.Count}", $"'{row.FieldPath}' of '{row.FromEntryId}' ({referrer.Describe()}) requires it, and it would be {own.Describe()}",
                        row.FromEntryId, own));
                }
            }
        }
        if (!was.Implies(own) && type.IsTreePage && after.Placement is not null)
        {
            // The pages under it narrow with it (publishing recomputes them after the writes): what requires one of them
            // must stay as narrow as it becomes, as for the entry itself.
            await CheckDescendantReferrersAsync(ctx, state, after.Entry.Id, own, problems, ct).ConfigureAwait(false);
        }
        if (problems.Count == 0)
        {
            return;
        }
        throw Fail.Validation(ValidationReason.ReferenceRestricted, "The entry can't be published",
            string.Join(" ", problems.Select(p => p.Message + ".").Distinct()),
            "A required reference's target must be readable by everyone who can read the entry that holds it: make the target as public as the referrer, make the referrer as narrow, or make the reference optional.",
            [.. problems.Select(p => new ProblemError(p.Pointer, "referenceRestricted", p.Message) { Target = p.Target })]);
    }

    /// <summary>
    /// The required-reference rule for the placed descendants of a page whose effective visibility narrows: each one that
    /// narrows with it (as <see cref="Visibilities.CascadeAsync"/> will recompute it; one the publish changes itself is
    /// checked on its own) must stay readable by everyone who can read what requires it. Referrers under the page are read
    /// as they will be too.
    /// </summary>
    private static async ValueTask CheckDescendantReferrersAsync(OperationContext ctx, FutureState state, Guid root, VisibilityRule rootAfter,
        List<(string Pointer, string Message, Guid Target, VisibilityRule Needs)> problems, CancellationToken ct)
    {
        var (computed, narrowed) = await NarrowedBelowAsync(ctx, state, new() { [root] = rootAfter }, ct).ConfigureAwait(false);
        if (narrowed.Count == 0)
        {
            return;
        }
        var referrers = await state.RequiredReferrersAsync([.. narrowed.Keys], ct).ConfigureAwait(false);
        await state.PrefetchEffectiveAsync(referrers.Select(r => r.FromEntryId).Where(id => !computed.ContainsKey(id)), ct).ConfigureAwait(false);
        foreach (var row in referrers.OrderBy(r => r.ToEntryId).ThenBy(r => r.FromEntryId))
        {
            var target = narrowed[row.ToEntryId];
            var referrer = computed.TryGetValue(row.FromEntryId, out var known) ? known : await state.EffectiveVisibilityAsync(row.FromEntryId, ct).ConfigureAwait(false);
            if (!referrer.Implies(target))
            {
                problems.Add(($"/referrers/{problems.Count}",
                    $"'{row.FieldPath}' of '{row.FromEntryId}' ({referrer.Describe()}) requires '{row.ToEntryId}', which is under it and would be {target.Describe()}",
                    row.FromEntryId, target));
            }
        }
    }

    /// <summary>
    /// The placed descendants of tree pages (<paramref name="computed"/>, with what they will be, which it adds the descendants' to) that the
    /// publish doesn't change itself and whose effective visibility narrows with theirs.
    /// </summary>
    private static async ValueTask<(Dictionary<Guid, VisibilityRule> Computed, Dictionary<Guid, VisibilityRule> Narrowed)> NarrowedBelowAsync(OperationContext ctx, FutureState state,
        Dictionary<Guid, VisibilityRule> computed, CancellationToken ct)
    {
        var narrowed = new Dictionary<Guid, VisibilityRule>();
        foreach (var row in await ctx.Content.GetVisibilityTreeAsync([.. computed.Keys], ct).ConfigureAwait(false))
        {
            if (state.Get(row.EntryId) is not null)
            {
                computed[row.EntryId] = await state.EffectiveVisibilityAsync(row.EntryId, ct).ConfigureAwait(false);
                continue;
            }
            var above = row.ParentId is { } p && computed.TryGetValue(p, out var parent) ? parent.Encoded : null;
            var now = Visibilities.Effective(ctx.Schema, row.Type, row.Visibility, above);
            computed[row.EntryId] = now;
            if (!VisibilityRule.Parse(row.EffectiveVisibility).Implies(now))
            {
                narrowed[row.EntryId] = now;
            }
        }
        return (computed, narrowed);
    }

    /// <summary>
    /// Reads what requires the entries a publish takes down or narrows, all at once, for <see cref="CheckReferrersAsync"/> and
    /// <see cref="CheckReferenceVisibilityAsync"/>: one of many pages listed in the same places would otherwise read each version that lists it again.
    /// </summary>
    public static async ValueTask PrefetchReferrersAsync(OperationContext ctx, FutureState state, IEnumerable<EntryOutcome> outcomes, CancellationToken ct)
    {
        var ids = new HashSet<Guid>();
        var roots = new Dictionary<Guid, VisibilityRule>();
        foreach (var (before, after) in outcomes.Select(o => (o.Before, o.After)))
        {
            var live = state.LiveKeys(after);
            if (state.LiveKeys(before).Any(k => !live.Contains(k)))
            {
                ids.Add(after.Entry.Id);
            }
            if (live.Count == 0)
            {
                continue;
            }
            var own = await state.EffectiveVisibilityAsync(after.Entry.Id, ct).ConfigureAwait(false);
            if (!VisibilityRule.Parse(before.Entry.EffectiveVisibility).Implies(own))
            {
                ids.Add(after.Entry.Id);
                if (after.Type.IsTreePage && after.Placement is not null)
                {
                    roots[after.Entry.Id] = own;
                }
            }
        }
        // Alone, its own check reads the same.
        if (roots.Count > 0 && ids.Count > 1)
        {
            ids.UnionWith((await NarrowedBelowAsync(ctx, state, roots, ct).ConfigureAwait(false)).Narrowed.Keys);
        }
        if (ids.Count > 0)
        {
            await state.PrefetchReferrersAsync(ids, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The other direction: an entry can't stop being live where published content requires it. Every required
    /// reference published content will hold to the entry must still resolve, through the referrer's locale fallback
    /// chain (a manual redirect's <c>to</c> through its from-path's locale chain), once the change is made (a referrer
    /// changed by the same publish counts as it will be). No force flag.
    /// </summary>
    public static async ValueTask CheckReferrersAsync(OperationContext ctx, FutureState state, LoadedEntry after, CancellationToken ct)
    {
        var entryId = after.Entry.Id;
        var referrers = await state.RequiredReferrersAsync([entryId], ct).ConfigureAwait(false);
        if (referrers.Count == 0)
        {
            return;
        }

        var stillLive = state.LiveKeys(after);
        var referrerDocs = await state.LiveDocumentsAsync([.. referrers.Select(r => r.FromEntryId).Distinct()], ct).ConfigureAwait(false);
        // Only redirects of the entry's own site point to it: a target needs a URL there.
        var siteId = after.Entry.SiteId;
        var storedRedirects = siteId is null ? new Dictionary<Guid, string>() : await state.StoredRedirectLocalesAsync(siteId, ct).ConfigureAwait(false);
        var broken = new List<(ReferenceRow Row, DocumentKey Doc)>();
        foreach (var row in referrers)
        {
            var changed = state.Get(row.FromEntryId);
            if (changed is { Type.IsRedirect: true } || (changed is null && storedRedirects.ContainsKey(row.FromEntryId)))
            {
                // One changed here whose from-path doesn't say its locale is refused when its route is planned.
                var redirectLocale = changed is null ? storedRedirects[row.FromEntryId] : Routing.RedirectLocale(ctx.Schema, changed);
                if (redirectLocale is not null && !IsLiveIn(stillLive, siteId, EntryLoader.FallbackChain(ctx.Schema, siteId, redirectLocale)))
                {
                    broken.Add((row, new DocumentKey(siteId, redirectLocale)));
                }
                continue;
            }
            // A reference in the invariant part applies wherever the referrer is live; one in a variant, in its locale.
            foreach (var doc in referrerDocs.GetValueOrDefault(row.FromEntryId) ?? [])
            {
                if ((row.FromLocale.Length == 0 || row.FromLocale == doc.Locale) &&
                    !IsLiveIn(stillLive, doc.SiteId, EntryLoader.FallbackChain(ctx.Schema, doc.SiteId, doc.Locale)))
                {
                    broken.Add((row, doc));
                }
            }
        }
        if (broken.Count == 0)
        {
            return;
        }

        throw Fail.Validation(ValidationReason.Referenced, "The entry is still required",
            $"Published content requires '{entryId}': {string.Join("; ", broken.Select(b => $"'{b.Row.FieldPath}' of '{b.Row.FromEntryId}' ({b.Doc.Locale})").Distinct())}.",
            "Change or unpublish those entries first. Required references can't point to an entry that isn't live.",
            [.. broken.Select((b, i) => new ProblemError($"/referrers/{i}", "referenced",
                $"'{b.Row.FieldPath}' of entry '{b.Row.FromEntryId}' requires it in '{b.Doc.Locale}'") { Target = b.Row.FromEntryId, Locale = b.Doc.Locale })]);
    }

    /// <summary>
    /// A term can't be its own ancestor in published content. Writes check this early, but two concurrent writes
    /// (A under B, B under A) each pass; the publish lock serialises publishes, so the ancestry is walked again here
    /// against the future state. The walk ends at a root, at the term itself (a cycle), or at a term already seen.
    /// </summary>
    public static async ValueTask CheckTermParentAsync(FutureState state, LoadedEntry after, CancellationToken ct)
    {
        if (!after.Type.IsTerm || after.Entry.Lifecycle != "active")
        {
            return;
        }
        var start = after.Entry.Id;
        var seen = new HashSet<Guid>();
        for (var current = await state.TermParentAsync(start, ct).ConfigureAwait(false); current is { } id && !state.RootedTerms.Contains(id);
            current = await state.TermParentAsync(id, ct).ConfigureAwait(false))
        {
            if (id == start)
            {
                throw Fail.Validation(ValidationReason.FieldInvalid, "The entry can't be published",
                    $"'parent' of '{start}' would make a cycle in published content: the parent term is under this term.",
                    "Choose a parent that isn't this term or one of its descendants.",
                    [new ProblemError("/fields/parent", "fieldInvalid", "The parent would make a cycle")]);
            }
            if (!seen.Add(id))
            {
                return;
            }
        }
        state.RootedTerms.Add(start);
        state.RootedTerms.UnionWith(seen);
    }

    /// <summary>
    /// The shared components this publish would leave holding themselves in published content, directly or through others, in any locale: each
    /// with the one it holds that leads back to it (itself, when direct). Two drafts can each be fine alone (A holds B, B holds A), so it is
    /// asked of the future state, under the publish lock. Reads nothing when no type published here may hold itself by the model.
    /// </summary>
    public static async ValueTask<IReadOnlyDictionary<Guid, Guid>> FindHoldingThemselvesAsync(FutureState state, IReadOnlyList<EntryOutcome> outcomes, CancellationToken ct)
    {
        var found = new Dictionary<Guid, Guid>();
        var published = outcomes.Where(o => o.Plan.Publish.Count > 0 && o.After.Type.MayHoldItself).Select(o => o.After.Entry.Id).ToList();
        if (published.Count == 0)
        {
            return found;
        }
        var held = await state.SharedComponentsAsync(published, ct).ConfigureAwait(false);

        // Without those that hold none, then those that hold none but these, and so on, so each is looked at once. Nothing is left, or what
        // holds itself and what holds that.
        var holders = held.SelectMany(h => h.Value, (h, component) => (Holder: h.Key, Component: component)).ToLookup(h => h.Component, h => h.Holder);
        var left = held.ToDictionary(h => h.Key, h => h.Value.Count);
        var ends = new Queue<Guid>(left.Where(l => l.Value == 0).Select(l => l.Key));
        while (ends.TryDequeue(out var id))
        {
            left.Remove(id);
            foreach (var holder in holders[id].Where(h => --left[h] == 0))
            {
                ends.Enqueue(holder);
            }
        }
        foreach (var start in published.Where(left.ContainsKey))
        {
            var seen = new HashSet<Guid>();
            var open = new Queue<(Guid Id, Guid Through)>(held[start].Select(id => (id, id)));
            while (open.TryDequeue(out var next))
            {
                if (next.Id == start)
                {
                    found[start] = next.Through;
                    break;
                }
                if (left.ContainsKey(next.Id) && seen.Add(next.Id))
                {
                    foreach (var id in held[next.Id])
                    {
                        open.Enqueue((id, next.Through));
                    }
                }
            }
        }
        return found;
    }

    /// <summary>The problem with a shared component that would hold itself, at the place that leads to it (<see cref="FindHoldingThemselvesAsync"/>).</summary>
    public static ProblemException HoldsItself(ContentSchema schema, LoadedEntry after, Guid through)
    {
        var id = after.Entry.Id;
        var (part, at) = after.AllParts.Where(p => p.Published is not null)
            .SelectMany(p => ValueWalker.References(schema, p.Schema, p.Schema.Upgrade(p.Published!.Data)), (p, r) => (p, r))
            .First(f => f.r.Kind == ReferenceKind.Component && f.r.Target == through);
        var message = $"'{at.Path}' holds {(through == id ? "the shared component itself" : $"'{through}', which holds this shared component, directly or through others")}";
        return Fail.Validation(ValidationReason.FieldInvalid, "The entry can't be published",
            $"The shared component '{id}' would hold itself in published content: {message}.",
            "Take the shared component out of one of them, then publish again.",
            [new ProblemError(at.Pointer, "fieldInvalid", message) { Entry = id, Locale = part.IsInvariant ? null : part.Locale }]);
    }

    /// <summary>
    /// Refuses <c>[Unique]</c> values another live entry of the type will have in the same site and locale. Runs under
    /// the publish lock, so two publishes can't both take a value. A retired field's value, which nobody can change, isn't checked.
    /// </summary>
    public static async ValueTask CheckUniqueAsync(OperationContext ctx, FutureState state, LoadedEntry after, CancellationToken ct)
    {
        var type = after.Type;
        var unique = type.Fields.Where(f => f.Constraints.Unique && !f.Retired).ToList();
        if (unique.Count == 0)
        {
            return;
        }
        var errors = new List<ProblemError>();
        foreach (var key in state.LiveKeys(after))
        {
            foreach (var field in unique)
            {
                var value = after.PublishedFieldValue(key.Locale, field.Key);
                if (FieldValues.IsEmpty(field, value))
                {
                    continue;
                }
                if (await state.FindDuplicateAsync(type.Key, key.SiteId, key.Locale, field.Key, value!, after.Entry.Id, ct).ConfigureAwait(false) is { } other)
                {
                    errors.Add(new ProblemError("/fields/" + field.Key, "notUnique", $"'{field.Key}' is {value!.ToJsonString()} in '{key.Locale}', like entry '{other}'"));
                }
            }
        }
        if (errors.Count > 0)
        {
            throw Fail.Validation(ValidationReason.NotUnique, "The entry can't be published",
                string.Join(" ", errors.Select(e => e.Message + ".")), "Choose a value no other live entry of the type has.", errors);
        }
    }

    /// <summary>
    /// The computed values of every document the entry will have, or the problem that they can't be computed: a publish writes all of
    /// an entry's documents again, also those in locales it doesn't change. Null for a type without computed values.
    /// </summary>
    public static IReadOnlyDictionary<DocumentKey, JsonObject?>? CheckComputed(OperationContext ctx, FutureState state, LoadedEntry after)
    {
        var type = after.Type;
        return type.Computed.Count == 0 ? null : state.LiveKeys(after).ToDictionary(key => key,
            key => ComputedValues.Published(ctx.Registry, type, type.UpgradeTaking(PublishedValues(after, key.Locale)), after.Entry.Id, key.Locale));
    }

    /// <summary>
    /// Refuses a change that would take a tree page's route away in a locale where it will still have live children:
    /// their URLs hang off its path.
    /// </summary>
    public static async ValueTask CheckChildrenAsync(OperationContext ctx, FutureState state, LoadedEntry before, LoadedEntry after, CancellationToken ct)
    {
        if (!before.Type.IsPage || before.Entry.SiteId is not { } siteId)
        {
            return;
        }
        var stillLive = state.LiveKeys(after).Select(k => k.Locale).ToHashSet();
        foreach (var key in LiveKeys(ctx.Schema, before).Where(k => !stillLive.Contains(k.Locale)))
        {
            var children = await state.RoutedChildrenAsync(before.Entry.Id, siteId, key.Locale, ct).ConfigureAwait(false);
            if (children.Count > 0)
            {
                throw Fail.Validation(ValidationReason.LiveChildren, "The page still has live children",
                    $"{children.Count} published page(s) sit under '{before.Entry.Id}' in '{key.Locale}' ({string.Join(", ", children)}).",
                    "Unpublish or move its children first.",
                    [.. children.Select((c, i) => new ProblemError($"/children/{i}", "liveChildren", $"Entry '{c}' is a live child in '{key.Locale}'") { Target = c, Locale = key.Locale })]);
            }
        }
    }

    /// <summary>
    /// Projects an entry's published documents from its state: one per (site, locale) where it is live, with the
    /// invariant part and the variant merged, references kept as ids, and its URL and alternates. Documents in
    /// locales where it is no longer live are removed. <paramref name="computed"/> are the computed values validation found
    /// (<see cref="CheckComputed"/>); without them they are computed here. <paramref name="planned"/> has the references it found.
    /// </summary>
    public static async ValueTask<IReadOnlyList<DocumentStub>> ProjectAsync(OperationContext ctx, LoadedEntry after, CancellationToken ct, IReadOnlyList<RouteRow>? canonicalRoutes = null,
        IReadOnlyDictionary<DocumentKey, JsonObject?>? computed = null, EntryOutcome? planned = null)
    {
        var entry = after.Entry;
        var type = after.Type;
        var live = entry.Lifecycle == "active" && entry.CreatedIn is null ? LiveKeys(ctx.Schema, after) : [];
        var routes = canonicalRoutes ?? (type.IsPage ? await ctx.Content.GetCanonicalRoutesAsync(entry.Id, ct).ConfigureAwait(false) : []);
        var stubs = new List<DocumentStub>();
        foreach (var (row, stub) in BuildDocuments(ctx, after, live, routes, updatedAtPublish: false, computed, planned))
        {
            await ctx.Content.UpsertPublishedDocumentAsync(row, ct).ConfigureAwait(false);
            stubs.Add(stub);
        }
        await ctx.Content.DeletePublishedDocumentsAsync(entry.Id, live, ct).ConfigureAwait(false);
        return stubs;
    }

    /// <summary>
    /// An entry's published documents as <paramref name="after"/> has them, in <paramref name="live"/>'s keys, without writing them:
    /// what <see cref="ProjectAsync"/> writes, and what a version overlay (ADR 0037) stores of a stored version. A document's
    /// <c>sys.updatedAt</c> is the time of the projection, or with <paramref name="updatedAtPublish"/> its parts' publish time
    /// (what it was when those versions were published).
    /// </summary>
    public static List<(PublishedDocumentRow Row, DocumentStub Stub)> BuildDocuments(OperationContext ctx, LoadedEntry after, IReadOnlyList<DocumentKey> live,
        IReadOnlyList<RouteRow> routes, bool updatedAtPublish, IReadOnlyDictionary<DocumentKey, JsonObject?>? computed = null, EntryOutcome? planned = null)
    {
        var entry = after.Entry;
        var type = after.Type;
        var result = new List<(PublishedDocumentRow, DocumentStub)>();
        foreach (var key in live)
        {
            var values = DocumentAssembly.Merge(after, key.Locale, draft: false);
            var main = type.HasVariants ? after.Variant(key.Locale)! : after.Invariant;
            var url = routes.FirstOrDefault(r => r.SiteId == key.SiteId && r.Locale == key.Locale)?.Path;
            var alternates = routes.Where(r => r.SiteId == key.SiteId && r.Locale != key.Locale).ToDictionary(r => r.Locale, r => r.Path, StringComparer.Ordinal);
            var publishedAt = after.PartsFor(key.Locale).Max(p => p.Part.PublishedAt ?? ctx.Now);
            var body = DocumentAssembly.Publish(ctx, after, key, values, new DocumentAssembly.Sys(
                main.Published!.Id,
                EntryStatus.Published,
                url,
                alternates,
                updatedAtPublish ? publishedAt : ctx.Now,
                publishedAt,
                main.Part.FirstPublishedAt ?? publishedAt), computed, planned?.TargetsOf(after, key));
            // The row's publish time (what listings sort and filter on as publishedAt) is the document's sys.publishedAt,
            // not the projection's time: a document projected again without its parts publishing (another locale's
            // publish, a schema action) keeps its place.
            // A document carrying fields this schema doesn't know is stamped with the applied manifest that describes
            // them; replicas on that manifest serve it as is, and this one hides those fields when reading.
            result.Add((new PublishedDocumentRow(
                key.SiteId, entry.Id, key.Locale, entry.Type,
                body.DocumentJson,
                [$"e:{entry.Id}"], ctx.View.IsOlder ? ctx.View.AppliedHash : body.CarriesUnknown ? ctx.View.AppliedHash : ctx.Schema.Hash, publishedAt)
            {
                RefIds = body.RefIds,
                SortKeysJson = body.SortKeysJson,
            },
                new DocumentStub(key.SiteId, key.Locale, body.Title, url)));
        }
        return result;
    }

    /// <summary>
    /// Reference stubs show an entry's title and URL. When a change alters them in any document (or removes one), the
    /// pages showing the stubs must be purged: the tags of every entry whose published version references this one.
    /// The tags are the referrers' <c>e:</c> tags alone; a caller emitting them on an event adds the budget tags with
    /// <see cref="WithBudgetTag"/>.
    /// </summary>
    public static async ValueTask<IReadOnlyList<string>> StubTagsAsync(OperationContext ctx, Guid entryId, IReadOnlyList<DocumentStub> before, CancellationToken ct)
    {
        var after = await ctx.Content.GetDocumentStubsAsync(entryId, ct).ConfigureAwait(false);
        if (SameStubs(before, after))
        {
            return [];
        }
        var referrers = await ctx.Content.GetReferencesToAsync(entryId, publishedOnly: true, ct).ConfigureAwait(false);
        return StubTags(entryId, before, after, referrers);
    }

    /// <summary>
    /// <see cref="StubTagsAsync"/> from what was read beforehand: the stubs after the projection (as it wrote them) and the
    /// published references to the entry. The publishing pipeline reads the references before its first write; a
    /// referrer whose references the same publish changes is published by it and carries its own tag.
    /// </summary>
    public static IReadOnlyList<string> StubTags(Guid entryId, IReadOnlyList<DocumentStub> before, IReadOnlyList<DocumentStub> after, IEnumerable<ReferenceRow> referrers) =>
        SameStubs(before, after) ? [] : [.. referrers.Select(r => r.FromEntryId).Where(id => id != entryId).Distinct().Order().Select(id => $"e:{id}")];

    /// <summary>
    /// The listing tags (<c>l:{site}:{type}:{locale}</c>, as the query engine and <c>SiteReader</c> tag a list) of the
    /// lists an entry's documents can be in: for each document, its site (every site of the model for a shared entry,
    /// which every site lists, whichever host serves it) in each locale whose reading chain reaches the document's
    /// locale (a list in nb shows an entry live only in en; a count or a reference in nn can show one live in en through
    /// the chain's fallbacks). A type without variants has a document in every locale it is live in, so it is tagged
    /// in each.
    /// </summary>
    public static IEnumerable<string> ListTags(ContentSchema schema, string type, IEnumerable<DocumentStub> documents)
    {
        IEnumerable<SiteDefinition> Sites(string? siteId) =>
            siteId is null ? schema.Sites : schema.FindSite(siteId) is { } site ? [site] : [];
        return documents
            .SelectMany(d => Sites(d.SiteId).SelectMany(s => s.Locales.Where(l => schema.ReadingChain(s, l).Contains(d.Locale)).Select(l => $"l:{s.Id}:{type}:{l}")))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
    }

    /// <summary>
    /// Adds the budget tag <c>x:{site}</c> to the cache tags of changed content: a response over the tag budget carries
    /// only <c>s:{site}</c> and <c>x:{site}</c> (docs/spec/06-api.md#caching), so a publish emits the site's <c>x:</c> tag
    /// whenever it can change that site's published content. Sites come from the tags' own site prefix (<c>r:</c>,
    /// <c>l:</c>, <c>s:</c>, <c>x:</c>), from <paramref name="sites"/> and, for a shared entry or referrer that can
    /// appear on any site when <paramref name="allSites"/> is true, from every site of the model.
    /// </summary>
    public static IReadOnlyList<string> WithBudgetTag(ContentSchema schema, IEnumerable<string> tags, IEnumerable<string>? sites = null, bool allSites = false)
    {
        var distinct = tags.Distinct(StringComparer.Ordinal).ToList();
        var touched = new SortedSet<string>(StringComparer.Ordinal);
        void Add(string? site)
        {
            if (!string.IsNullOrEmpty(site))
            {
                touched.Add(site);
            }
        }
        foreach (var tag in distinct)
        {
            var parts = tag.Split(':');
            if (parts.Length >= 2 && parts[0] is "r" or "l" or "s" or "x")
            {
                Add(parts[1]);
            }
        }
        foreach (var site in sites ?? [])
        {
            Add(site);
        }
        if (allSites)
        {
            foreach (var site in schema.Sites)
            {
                Add(site.Id);
            }
        }
        foreach (var site in touched)
        {
            distinct.Add($"x:{site}");
        }
        return distinct.Distinct(StringComparer.Ordinal).ToList();
    }

    private static bool SameStubs(IReadOnlyList<DocumentStub> before, IReadOnlyList<DocumentStub> after)
    {
        static string Key(DocumentStub s) => $"{s.SiteId}|{s.Locale}|{s.Title}|{s.Url}";
        return before.Select(Key).Order(StringComparer.Ordinal).SequenceEqual(after.Select(Key).Order(StringComparer.Ordinal));
    }
}
