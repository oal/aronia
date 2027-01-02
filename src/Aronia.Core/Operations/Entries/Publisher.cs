using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Events;
using Aronia.Json;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>What one publish does to one entry: the parts it publishes (from its layer's drafts) and unpublishes, and its lifecycle.</summary>
internal sealed record EntryPlan(LoadedEntry Before)
{
    /// <summary>Parts whose draft in the plan's layer becomes the published version.</summary>
    public IReadOnlyList<PartState> Publish { get; init; } = [];

    /// <summary>Parts taken out of published state.</summary>
    public IReadOnlyList<PartState> Unpublish { get; init; } = [];

    /// <summary>The entry's lifecycle afterwards, when it changes (<c>deleted</c>, or <c>active</c> for a restore).</summary>
    public string? Lifecycle { get; init; }

    /// <summary>The entry was created in the changeset being published, and now exists outside it.</summary>
    public bool Create { get; init; }

    /// <summary>A tree move: the page's new parent and sort key (its materialised path is written with it).</summary>
    public PlacementRow? Move { get; init; }

    /// <summary>The page's routes are recomputed (its type's route pattern, or its site's routing, changed in a schema plan).</summary>
    public bool Reroute { get; init; }

    /// <summary>
    /// Where a rerouted page's canonical routes were (by site and locale) before the schema plan moved the prefix they hang
    /// off, and whether that prefix's old path is another prefix's now, so the prefix redirect from it is gone.
    /// </summary>
    public IReadOnlyDictionary<(string Site, string Locale), (string Path, bool PrefixTaken)>? EarlierPaths { get; init; }

    /// <summary>
    /// Where a rerouted page's fallback routes were (by site and locale) before the schema plan moved the prefix they hang
    /// off: the stored route already has the new prefix.
    /// </summary>
    public IReadOnlyDictionary<(string Site, string Locale), string>? EarlierFallbackPaths { get; init; }

    /// <summary>The plan publishes nothing and changes nothing but routes.</summary>
    public bool OnlyReroutes => Reroute && (this with { Reroute = false }).IsEmpty;

    /// <summary>The entry's new own visibility (<see cref="VisibilityRule.Encoded"/>), when it changes (M20).</summary>
    public string? Visibility { get; init; }

    /// <summary>The structural changes a changeset holds for the entry (a changeset's plans; empty otherwise).</summary>
    public IReadOnlyList<ChangeRow> Changes { get; init; } = [];

    /// <summary>End-time changes by part (<see cref="Storage.PartRow.Invariant"/> for the whole entry), null clearing the time.</summary>
    public IReadOnlyDictionary<string, DateTimeOffset?> PublishUntilChanges { get; init; } = new Dictionary<string, DateTimeOffset?>();

    /// <summary>Parts taken down by an end time coming due in this same publish: Aronia's own act, which its events and history say so.</summary>
    public IReadOnlyList<PartState> Takedown { get; init; } = [];

    /// <summary>Carried-only drafts whose language isn't live at the publish's moment: kept, and left out of the publish.</summary>
    public IReadOnlyList<PartState> SkippedCarried { get; init; } = [];

    public bool IsEmpty => Publish.Count == 0 && Unpublish.Count == 0 && Takedown.Count == 0 && Lifecycle is null && !Create && Move is null && !Reroute && Visibility is null && PublishUntilChanges.Count == 0;
}

/// <summary>An entry's plan with its state after the publish, computed before anything is written.</summary>
internal sealed class EntryOutcome(EntryPlan plan, LoadedEntry after, IReadOnlyList<(PartState Before, PartState After)> published)
{
    public EntryPlan Plan { get; } = plan;

    public LoadedEntry Before => Plan.Before;

    public LoadedEntry After { get; set; } = after;

    public IReadOnlyList<(PartState Before, PartState After)> Published { get; } = published;

    /// <summary>The routes the entry will have (canonical and fallback), planned during validation.</summary>
    public IReadOnlyList<RouteRow> Routes { get; set; } = [];

    /// <summary>A manual redirect entry's redirect routes, planned during validation.</summary>
    public IReadOnlyList<RouteRow> Redirects { get; set; } = [];

    /// <summary>The computed values of the documents the entry will have, computed during validation (<see cref="Publishing.CheckComputed"/>).</summary>
    public IReadOnlyDictionary<DocumentKey, JsonObject?>? Computed { get; set; }

    /// <summary>The references of the documents the entry will have, found during validation.</summary>
    public Publishing.EntryReferences? References { get; private set; }

    private readonly Dictionary<DocumentKey, (JsonObject? Invariant, JsonObject? Variant)> _looked = [];

    /// <summary>
    /// Finds the references of the entry's documents in <paramref name="live"/>, and gives those of the published parts whose target's type
    /// must be read (<see cref="FieldValues.DoubtfulTargets(ContentSchema, IFieldSet, JsonObject)"/>). They look through one copy
    /// (<see cref="LoadedEntry.ToLookThrough"/>), which is kept for the field rules (<see cref="Looked"/>) until <see cref="LetGo"/>.
    /// </summary>
    public IReadOnlyList<Guid> FindReferences(OperationContext ctx, IReadOnlyList<DocumentKey> live)
    {
        foreach (var key in live)
        {
            _looked[key] = Stored(After, key);
        }
        _copy = After.ToLookThrough();
        References = Publishing.ReferencesIn(ctx, _copy, live);
        foreach (var (_, part) in Published)
        {
            _versionReferences[part.Published!.Data] = [.. ValueWalker.References(ctx.Schema, part.Schema, Looked(part.Locale))];
        }
        return [.. Published.SelectMany(p => FieldValues.DoubtfulTargets(ctx.Schema, p.After.Schema, Looked(p.After.Locale)))];
    }

    /// <summary>What the field rules say of its published parts, when they could be checked as its references were found.</summary>
    public IReadOnlyList<(PartState Part, FieldIssue Issue)>? Issues { get; set; }

    private LoadedEntry? _copy;

    private readonly Dictionary<JsonObject, IReadOnlyList<ReferenceOccurrence>> _versionReferences = new(ReferenceEqualityComparer.Instance);

    /// <summary>A published part's version values, to be looked through and not changed: the copy its references were found in, until <see cref="LetGo"/>.</summary>
    public JsonObject Looked(string locale) => (_copy ??= After.ToLookThrough()).AllParts.First(p => p.Locale == locale).Published!.Data;

    /// <summary>Lets go of the copy: a publish holds its outcomes until the last entry is written.</summary>
    public void LetGo() => _copy = null;

    /// <summary>The references in a version the publish makes, as validation found them.</summary>
    public IReadOnlyList<ReferenceOccurrence> VersionReferences(ContentSchema schema, PartSchema part, VersionRow version) =>
        _versionReferences.TryGetValue(version.Data, out var found) ? found : [.. ValueWalker.References(schema, part, (JsonObject)version.Data.DeepClone())];

    /// <summary>The entries a document refers to, found during validation, while <paramref name="entry"/> has the versions that were validated.</summary>
    public IReadOnlyList<Guid>? TargetsOf(LoadedEntry entry, DocumentKey key) =>
        _looked.TryGetValue(key, out var looked) && Stored(entry, key) is var (invariant, variant)
            && ReferenceEquals(looked.Invariant, invariant) && ReferenceEquals(looked.Variant, variant)
            ? References?.Targets.GetValueOrDefault(key) : null;

    private static (JsonObject? Invariant, JsonObject? Variant) Stored(LoadedEntry entry, DocumentKey key) =>
        (entry.Invariant.Published?.Data, entry.Type.HasVariants ? entry.Variant(key.Locale)?.Published?.Data : null);

    /// <summary>The canonical routes the entry will have.</summary>
    public IReadOnlyList<RouteRow> CanonicalRoutes => [.. Routes.Where(r => r.Kind == RouteRow.Canonical)];

    private readonly List<RouteRow> _movedAnchors = [];

    /// <summary>
    /// Stored anchor rows (mounts and reference prefixes) the publish moves because of this entry: the routes below
    /// them change URL in one row, so their <c>a:{id}</c> tag goes in the entry's events, and drafted pages below them
    /// are locked and projected again.
    /// </summary>
    public IReadOnlyList<RouteRow> MovedAnchors => _movedAnchors;

    public void AddMovedAnchor(RouteRow anchor)
    {
        if (!_movedAnchors.Any(a => a.Id == anchor.Id))
        {
            _movedAnchors.Add(anchor);
        }
    }
}

/// <summary>What a publish wrote for one entry.</summary>
internal sealed record EntryPublication(Guid EntryId, LoadedEntry After, IReadOnlyList<PublishedPart> Published, IReadOnlyList<string?> Unpublished,
    IReadOnlyList<FieldChange> Changes, IReadOnlyList<RouteRow> Routes, IReadOnlyList<string> CacheTags)
{
    /// <summary>Descendants whose routes moved with the entry.</summary>
    public IReadOnlyList<Guid> Moved { get; init; } = [];

    /// <summary>The paths this entry's own routes left, for the publish's route-history write.</summary>
    public IReadOnlyList<RouteHistoryRow> History { get; init; } = [];
}

/// <summary>Who writes one entry of a publish, and the changeset it belongs to: an end-time takedown is Aronia's own act, not the changeset's.</summary>
internal sealed record PublishParty(Actor Actor, Guid? ChangesetId, bool Takedown)
{
    public static PublishParty For(OperationContext ctx, Guid? changesetId) => new(ctx.Actor, changesetId, false);
}

/// <summary>
/// The one publishing pipeline every change to published state goes through: an entry publish, unpublish and delete
/// (one entry, the shared drafts) and a changeset publish (many entries, the changeset's drafts and structural
/// changes). It computes every entry's after-state, validates them together against the future published state, and
/// then writes versions, the reference index, placements, routes, published documents, rebased drafts with conflict
/// markers, draft documents and events, all in the caller's transaction. Callers hold the publish lock (ADR 0019).
/// </summary>
internal static class Publisher
{
    /// <summary>Computes each entry's state after the publish. Version numbers are filled in when written.</summary>
    public static List<EntryOutcome> Prepare(OperationContext ctx, IReadOnlyList<EntryPlan> plans, Guid? changesetId)
    {
        var outcomes = new List<EntryOutcome>();
        foreach (var plan in plans)
        {
            var before = plan.Before;
            var entry = before.Entry with
            {
                Lifecycle = plan.Lifecycle ?? before.Entry.Lifecycle,
                CreatedIn = plan.Create ? null : before.Entry.CreatedIn,
                Visibility = plan.Visibility ?? before.Entry.Visibility,
            };
            var after = before with { Entry = entry, Placement = plan.Move ?? before.Placement, VisibilityChange = null };
            var published = new List<(PartState, PartState)>();
            // Now, unless the entry was never published and came with its original publish time.
            var publishedAt = OriginalPublishTimes.For(ctx, before);
            var versions = plan.Publish.ToDictionary(p => p.Locale, _ => ctx.NewId(), StringComparer.Ordinal);
            var taken = plan.Unpublish.Select(p => p.Locale).ToHashSet(StringComparer.Ordinal);
            foreach (var part in plan.Publish)
            {
                var raw = part.RawCurrent;
                var data = part.Schema.UpgradeTaking(raw);
                part.Schema.CarryInto(data, raw);
                var version = new VersionRow(
                    versions[part.Locale], entry.Id, part.Locale, 0, "published", data, part.IsInvariant ? after.CurrentParent : null, ctx.VersionHash,
                    part.Base is null ? [] : [part.Base.Id], changesetId, ctx.Actor.ToRef(), ctx.Now)
                {
                    Visibility = part.IsInvariant ? entry.Visibility : null,
                    Beside = Checkpoints.Beside(before, part, other => versions.TryGetValue(other.Locale, out var made) ? made : taken.Contains(other.Locale) ? null : other.Part.PublishedVersionId),
                };
                var row = part.Part with
                {
                    PublishedVersionId = version.Id,
                    PublishedAt = publishedAt,
                    FirstPublishedAt = part.Part.FirstPublishedAt ?? publishedAt,
                    UpdatedAt = ctx.Now,
                };
                if (plan.PublishUntilChanges.TryGetValue(part.Locale, out var until))
                {
                    row = row with { PublishUntil = until, PublishUntilFailure = null, PublishUntilRetryAt = null, PublishUntilAttempts = 0 };
                }
                else if (plan.Takedown.Any(p => p.Locale == part.Locale))
                {
                    // The end time came due before the changeset at the same moment; the new version has none.
                    row = row with { PublishUntil = null, PublishUntilFailure = null, PublishUntilRetryAt = null, PublishUntilAttempts = 0 };
                }
                var state = part with { Part = row, Draft = null, Published = version, LastPublished = null };
                published.Add((part, state));
                after = after.WithPart(state);
            }
            foreach (var part in plan.Unpublish)
            {
                after = after.WithPart(part with
                {
                    Part = part.Part with
                    {
                        PublishedVersionId = null, PublishedAt = null, UpdatedAt = ctx.Now,
                        PublishUntil = null, PublishUntilFailure = null, PublishUntilRetryAt = null, PublishUntilAttempts = 0,
                    },
                    Published = null,
                    LastPublished = part.Published,
                });
            }
            foreach (var (locale, until) in plan.PublishUntilChanges)
            {
                var part = after.AllParts.FirstOrDefault(p => p.Locale == locale)
                    ?? throw new InvalidOperationException($"The entry '{entry.Id}' has no part '{locale}' to set an end time on.");
                if (plan.Publish.Any(p => p.Locale == locale) || plan.Unpublish.Any(p => p.Locale == locale))
                {
                    continue; // already written its new time, or cleared it
                }
                after = after.WithPart(part with
                {
                    Part = part.Part with
                    {
                        PublishUntil = until, PublishUntilFailure = null, PublishUntilRetryAt = null, PublishUntilAttempts = 0, UpdatedAt = ctx.Now,
                    },
                });
            }
            outcomes.Add(new EntryOutcome(plan, after, published));
        }
        return outcomes;
    }

    /// <summary>The way out of a language without a required text, in a changeset that takes writes.</summary>
    internal const string TakeOut = " Or take that language out with changesets.removeEntry, with parts naming it.";

    /// <summary>The same in a scheduled changeset, which takes no writes.</summary>
    internal const string TakeOutScheduled = " The changeset is scheduled: unschedule it first (changesets.unschedule), take that language out with changesets.removeEntry and parts naming it, then schedule it and update it again.";

    /// <summary>
    /// Validates the publish as a whole against <paramref name="state"/> (the future published state before it), which
    /// it then holds the publish's after-states and planned routes. Without <paramref name="problems"/> it throws the first
    /// problem found; with one it works in phases (entries, then routes) and collects them, going on to the next phase
    /// only when a phase found nothing. The route phase collects each page's and redirect's problems (paths that can't be
    /// planned at all stop it before the route checks, and the move checks after those stop at the first). Scheduled changesets are
    /// checked after this by <see cref="ChangesetPublishing.ValidateNowAsync"/>, which collects only the first one broken.
    /// </summary>
    public static async ValueTask ValidateAsync(OperationContext ctx, FutureState state, IReadOnlyList<EntryOutcome> outcomes, Guid? changesetId, CancellationToken ct,
        ICollection<ChangesetProblem>? problems = null, DateTimeOffset? publishMoment = null)
    {
        await using var validationScope = ctx.Validators.CreateScope();
        foreach (var outcome in outcomes)
        {
            state.Apply(outcome.After);
        }

        // One page alone asks for each of these once.
        if (outcomes.Count > 1)
        {
            await state.PrefetchTreeAsync([.. outcomes.Where(o => o.After.Type.IsTreePage).Select(o => o.After)], ct).ConfigureAwait(false);
        }
        // Pages losing a language ask for their routed children once each in CheckChildrenAsync; read them together.
        var routed = new List<(Guid Entry, string SiteId, string Locale)>();
        foreach (var outcome in outcomes.Where(o => o.Before.Type.IsPage && o.Before.Entry.SiteId is not null))
        {
            var before = state.LiveKeys(outcome.Before);
            var after = state.LiveKeys(outcome.After);
            if (before.Any(k => !after.Contains(k)))
            {
                routed.AddRange(before.Select(k => (outcome.Before.Entry.Id, outcome.Before.Entry.SiteId!, k.Locale)));
            }
        }
        if (routed.Count > 0)
        {
            await state.PrefetchRoutedChildrenAsync(routed, ct).ConfigureAwait(false);
        }

        var judged = outcomes.Where(o => !o.Plan.OnlyReroutes).ToList();
        var doubtful = new List<Guid>();
        foreach (var outcome in judged)
        {
            var targets = outcome.FindReferences(ctx, state.LiveKeys(outcome.After));
            outcome.Issues = null;
            if (targets.Count == 0)
            {
                // Nothing to read before its fields are checked: they are while its values are open, which then aren't held.
                outcome.Issues = FieldIssues(ctx, state, outcome);
                outcome.LetGo();
            }
            doubtful.AddRange(targets);
        }
        await state.PrefetchTargetTypesAsync(doubtful, ct).ConfigureAwait(false);

        await Publishing.PrefetchReferrersAsync(ctx, state, judged, ct).ConfigureAwait(false);
        await PublishUntilRules.PrefetchAsync(ctx, state, judged, ct).ConfigureAwait(false);

        var holdingThemselves = await Publishing.FindHoldingThemselvesAsync(state, outcomes, ct).ConfigureAwait(false);

        // [RequiresTargetLanguage] is judged only when the entry's content is published: an unpublish, an end time or a move
        // of an entry that was live before the mark was added isn't refused.
        await state.PrefetchEntryVariantsAsync(judged.Where(o => o.Plan.Publish.Count > 0)
            .SelectMany(o => o.References!.TargetLanguage).Select(x => x.Ref.Target), changesetId, ct).ConfigureAwait(false);

        // A page whose routes alone are recomputed isn't published: what is published stays under rules that came after it
        // (a target's new minimum visibility, [Unique]) until it is published again, as with every schema change.
        foreach (var outcome in judged)
        {
            try
            {
                await ValidateEntryAsync(ctx, state, outcome, holdingThemselves, outcomes.Count, changesetId, publishMoment ?? ctx.Now, validationScope, ct).ConfigureAwait(false);
            }
            catch (ProblemException ex) when (!Fail.IsBusy(ex))
            {
                // Named, so a caller that publishes many entries (environment sync) can tell which one failed.
                var named = ex.Entry is null
                    ? new ProblemException(ex.Problem with
                    {
                        EntryType = ex.Problem.EntryType ?? outcome.After.Entry.Type,
                        EntrySite = ex.Problem.EntrySite ?? outcome.After.Entry.SiteId,
                    }) { Entry = outcome.After.Entry.Id }
                    : ex;
                if (problems is null)
                {
                    throw named;
                }
                problems.Add(new ChangesetProblem(named.Entry, named.Problem));
            }
            outcome.LetGo();
        }

        if (problems is { Count: > 0 })
        {
            return;
        }

        // Routes: planned in dependency order, then checked for collisions and for the moves they cause.
        await Routing.PlanAsync(ctx, state, outcomes, ct, problems).ConfigureAwait(false);
    }

    private static async ValueTask ValidateEntryAsync(OperationContext ctx, FutureState state, EntryOutcome outcome, IReadOnlyDictionary<Guid, Guid> holdingThemselves, int count,
        Guid? changesetId, DateTimeOffset publishMoment, ValidationScope validationScope, CancellationToken ct)
    {
        var before = outcome.Before;
        var after = outcome.After;
        var entry = after.Entry;
        var parts = outcome.Plan.Publish;

        if (parts.Count > 0 && entry.Lifecycle != "active")
        {
            throw Fail.Validation(ValidationReason.EntryDeleted, "The entry can't be published",
                $"The entry '{entry.Id}' is deleted, so its drafts can't go live.",
                changesetId is null ? "Restore it first (entries.restore)." : "Add a restore of the entry to the changeset (entries.restore with the changeset), or remove its drafts.",
                [new ProblemError("/entry", "entryDeleted", "The entry is deleted")]);
        }

        CheckConflicts(entry.Id, parts);
        if (outcome.Plan.Lifecycle == "deleted" && after.Type.IsSingleton && after.Type.SingletonKey is null)
        {
            throw Fail.Validation(ValidationReason.Singleton, "A singleton can't be deleted",
                $"'{entry.Id}' is its site's {entry.Type}{(entry.SingletonKey is { Length: > 0 } key ? $" '{key}'" : "")}, which always exists.",
                "Change its fields, or unpublish it.", [new ProblemError("/entry", "singleton", "Singletons can't be deleted")]);
        }
        if (outcome.Plan.Lifecycle == "active" && before.Entry.Lifecycle == "deleted")
        {
            await CheckRestoredKeyAsync(ctx, after, ct).ConfigureAwait(false);
        }
        if (outcome.Plan.Move is not null)
        {
            await CheckMoveAsync(ctx, state, after, ct, layer: changesetId).ConfigureAwait(false);
        }

        // Publishing order: a variant can't go live before the invariant part.
        if (parts.Any(p => !p.IsInvariant) && after.Invariant.Published is null)
        {
            var locales = parts.Where(p => !p.IsInvariant).Select(p => p.Locale).ToList();
            throw Fail.Validation(ValidationReason.InvariantNotPublished, "The entry can't be published",
                $"The {string.Join(", ", locales.Select(l => $"'{l}'"))} variant of '{entry.Id}' can't go live before the entry's shared fields (its invariant part) are published.",
                changesetId is null ? "Publish the invariant part with it (invariant: true), or publish it first." : "Add the invariant part to the changeset, or publish it first.",
                [new ProblemError("/invariant", "invariantNotPublished", "The invariant part has never been published")],
                changesetId is { } cs
                    ? new ProblemFix("changesets.addEntry", new JsonObject
                    {
                        ["changeset"] = cs.ToString(),
                        ["entry"] = entry.Id.ToString(),
                        ["parts"] = new JsonArray("invariant"),
                        ["from"] = Forking.FromShared,
                    })
                    : new ProblemFix("entries.publish", new JsonObject
                    {
                        ["entry"] = entry.Id.ToString(),
                        ["locales"] = new JsonArray([.. locales.Select(l => (JsonNode)l)]),
                        ["invariant"] = true,
                    }));
        }

        // Field rules on every published part's merged result: exactly the fields each draft changed, over what is
        // published now.
        var issues = outcome.Issues ?? FieldIssues(ctx, state, outcome);
        if (issues.Count > 0)
        {
            var reason = issues.Any(i => i.Issue.Code == "requiredMissing") ? ValidationReason.RequiredMissing : ValidationReason.FieldInvalid;
            var changesetState = changesetId is { } stateId
                ? (await ctx.Content.GetChangesetAsync(stateId, ct).ConfigureAwait(false))?.State
                : null;
            ProblemFix? incompleteFix = null;
            if (changesetId is { } incompleteChangeset && issues.FirstOrDefault(i => i.Issue.Code == "requiredMissing").Part is { } incompletePart)
            {
                incompleteFix = changesetState is not (ChangesetStates.Open or ChangesetStates.InReview or ChangesetStates.Approved)
                    ? new ProblemFix("changesets.unschedule", new JsonObject { ["changeset"] = incompleteChangeset.ToString() })
                    : new ProblemFix("changesets.removeEntry", new JsonObject
                    {
                        ["changeset"] = incompleteChangeset.ToString(),
                        ["entry"] = entry.Id.ToString(),
                        ["parts"] = new JsonArray(incompletePart.IsInvariant ? "invariant" : incompletePart.Locale),
                        // Without it the draft is thrown away for good. An entry created in the changeset refuses it and says why.
                        ["move"] = true,
                    });
            }
            static string Describe((PartState Part, FieldIssue Issue) i) =>
                i.Issue.Message + (i.Issue.Item is { } item ? $" in item '{item}'" : "") + (i.Part.IsInvariant ? "" : $" in '{i.Part.Locale}'");
            var missing = issues.Where(i => i.Issue.Code == "requiredMissing" && !i.Part.IsInvariant)
                .Select(i => (i.Issue.Item, i.Part.Locale)).Distinct().ToList();
            var hint = "Set the fields listed in 'errors' on the draft, then publish again.";
            if (missing.Count > 0)
            {
                hint += " The required text is missing in " +
                    string.Join(", ", missing.Select(m => (m.Item is null ? "the language" : $"item '{m.Item}' in") + $" '{m.Locale}'")) + ".";
                if (incompleteFix?.Operation == "changesets.unschedule")
                {
                    hint += TakeOutScheduled;
                }
                else if (incompleteFix?.Operation == "changesets.removeEntry")
                {
                    hint += TakeOut;
                }
            }
            hint += parts.SelectMany(p => RetiredTexts(p, p.CurrentFields)).Any()
                ? " A retired field can't be set: discard the draft if the entry is published, or leave [Filterable] (on a slug, [Sortable] too) off the field in the model."
                : "";
            throw Fail.Validation(reason, "The entry can't be published",
                string.Join(" ", issues.Select(i => Describe(i) + ".")) +
                    (count > 1 ? $" (entry '{entry.Id}')" : ""),
                hint,
                [.. issues.Select(i => new ProblemError(i.Issue.Path, i.Issue.Code, Describe(i))
                {
                    Entry = entry.Id,
                    Locale = i.Part.IsInvariant ? null : i.Part.Locale,
                })],
                fix: incompleteFix);
        }

        await Publishing.CheckUniqueAsync(ctx, state, after, ct).ConfigureAwait(false);
        await Publishing.CheckTermParentAsync(state, after, ct).ConfigureAwait(false);
        if (holdingThemselves.TryGetValue(entry.Id, out var through))
        {
            throw Publishing.HoldsItself(ctx.Schema, after, through);
        }
        var (required, targetLanguage) = (outcome.References!.Required, outcome.References.TargetLanguage);
        await Publishing.CheckRequiredReferencesAsync(ctx, state, after, required, ct).ConfigureAwait(false);
        if (parts.Count > 0)
        {
            Publishing.CheckTargetLanguages(ctx, state, after, targetLanguage, changesetId);
        }
        await Publishing.CheckReferenceVisibilityAsync(ctx, state, before, after, required, ct).ConfigureAwait(false);

        // A passed end time is reported before the refusals of the unpublish it would cause: the time can't succeed whatever else changes.
        PublishUntilRules.ValidatePassed(ctx, state, outcome, publishMoment);

        var liveBefore = state.LiveKeys(before);
        var liveAfter = state.LiveKeys(after);
        if (liveBefore.Any(k => !liveAfter.Contains(k)))
        {
            await Publishing.CheckReferrersAsync(ctx, state, after, ct).ConfigureAwait(false);
            await Publishing.CheckChildrenAsync(ctx, state, before, after, ct).ConfigureAwait(false);
        }

        await PublishUntilRules.ValidateAsync(ctx, state, outcome, required, ct).ConfigureAwait(false);

        // Last: a field that breaks a rule says more than the model's code failing on it.
        outcome.Computed = Publishing.CheckComputed(ctx, state, after);
        // And after every core check: the host's own publish checks, once for each language this publish makes live.
        ctx.Validators.Validate(state, outcome, validationScope, ct);
    }

    /// <summary>What the field rules say of the versions the publish makes of an entry's parts.</summary>
    private static IReadOnlyList<(PartState Part, FieldIssue Issue)> FieldIssues(OperationContext ctx, FutureState state, EntryOutcome outcome) =>
        [.. outcome.Plan.Publish.SelectMany(p =>
        {
            var fields = outcome.Looked(p.Locale);
            return FieldValues.Check(p.Schema, fields, ctx.Schema, ctx.Patterns, targetType: state.TargetType).Concat(RichTextNodes(ctx, p, fields)).Concat(RetiredTexts(p, fields)).Select(i => (p, i));
        })];

    /// <summary>
    /// The texts in a part's retired fields that their indexes can't hold. Nobody can shorten one, so what is published already may be again:
    /// the index holds it.
    /// </summary>
    private static IEnumerable<FieldIssue> RetiredTexts(PartState part, JsonObject fields)
    {
        foreach (var field in part.Schema.Fields.Where(f => f.Retired))
        {
            if (FieldValues.TooLongToIndex(field, fields[field.Key], "/fields/" + field.Key) is { } issue &&
                (part.Published is null || !JsonNode.DeepEquals(fields[field.Key], part.BaseFields[field.Key])))
            {
                yield return issue;
            }
        }
    }

    /// <summary>
    /// A part's rich-text node limit on its merged result (06): a field-level merge can put together fields that each
    /// draft kept within the limit. A part already published with more nodes may publish again, but not grow.
    /// </summary>
    private static IEnumerable<FieldIssue> RichTextNodes(OperationContext ctx, PartState part, JsonObject fields)
    {
        var limit = ctx.RichText.MaxNodes;
        var (nodes, _, _) = RichTextBudget.Count(ctx.Schema, part.Schema, fields, limit);
        if (nodes <= limit)
        {
            yield break;
        }
        var had = part.Published is { } published ? RichTextBudget.Count(ctx.Schema, part.Schema, part.Schema.Upgrade(published.Data)).Nodes : 0;
        var allowed = Math.Max(limit, had);
        var (after, field, pointer) = RichTextBudget.Count(ctx.Schema, part.Schema, fields, allowed);
        if (after > allowed)
        {
            yield return new FieldIssue(pointer!, "fieldInvalid", RichTextBudget.Message(field!, allowed));
        }
    }

    /// <summary>
    /// A tree move's rules, against the future state: the parent is an active tree page of the same site that takes the
    /// page as a child (or the page may be a root), and the page doesn't end up among its own ancestors. With
    /// <paramref name="drafted"/> (a move written as a drafted place or recorded in a changeset, before any publish), the
    /// ancestors of a page that isn't placed are followed through its drafted place, as the shared draft's tree shows them:
    /// a parent under the page only by its drafted place is in its subtree too. With <paramref name="layerParents"/> (a move
    /// recorded in a changeset: where the changeset's own moves and creates put pages), those come first, so a move under a
    /// page the changeset has already put below this one is a cycle too. <paramref name="layer"/> is the changeset the move is
    /// recorded in or published from. A parent created in that changeset takes no page from elsewhere, unless the move is
    /// a step of environment sync (<c>ctx.MovesUnderCreatedParents</c>); with <paramref name="toAnotherParent"/> false the
    /// page is under it already and only its order changes.
    /// </summary>
    public static async ValueTask CheckMoveAsync(OperationContext ctx, FutureState state, LoadedEntry after, CancellationToken ct, bool drafted = false,
        IReadOnlyDictionary<Guid, Guid?>? layerParents = null, Guid? layer = null, bool toAnotherParent = true)
    {
        var entry = after.Entry;
        if (!after.Type.IsTreePage)
        {
            throw Fail.Usage(UsageReason.BadInput, $"'{entry.Type}' pages aren't placed in the tree, so they can't be moved.", "Only tree pages (.Parent().Slug()) move.");
        }
        if (after.CurrentParent is not { } parentId)
        {
            if (!after.Type.AllowsRoot)
            {
                throw Fail.Validation(ValidationReason.NotAllowedChild, "The page needs a parent",
                    $"'{entry.Type}' pages go under a page of type {string.Join(" or ", (after.Type.Manifest.ParentTypes ?? []).Select(t => $"'{t}'"))}, so it can't be a root.",
                    "Move it under a parent of an allowed type.", [new ProblemError("/parent", "notAllowedChild", "A parent of an allowed type is required")]);
            }
            return;
        }
        var parent = await state.EntryRowAsync(parentId, ct).ConfigureAwait(false);
        var parentType = parent is null ? null : ctx.Schema.FindType(parent.Type);
        // Told last, since publishing the parent doesn't help a page that it can't hold.
        var createdHere = parent?.CreatedIn is { } createdIn && createdIn == layer;
        if (parent is null || parent.Lifecycle != "active" || (parent.CreatedIn is not null && !createdHere) || parentType is not { IsTreePage: true } || parent.SiteId != entry.SiteId)
        {
            throw Fail.Validation(ValidationReason.NotAllowedChild, "The parent can't hold this page",
                $"The new parent '{parentId}' must be an active tree page in the site '{entry.SiteId}'.",
                errors: [new ProblemError("/parent", "notAllowedChild", "The parent must be a tree page in the same site")]);
        }
        if (!parentType.AllowsChild(after.Type))
        {
            throw Fail.Validation(ValidationReason.NotAllowedChild, "The parent can't hold this page",
                $"A '{entry.Type}' can't be a child of a '{parentType.Key}' (its [ChildTypes]/[LeafPage], or the page's [ParentTypes]).",
                "Choose a parent of an allowed type.", [new ProblemError("/parent", "notAllowedChild", "The parent doesn't take this page type")]);
        }
        var seen = new HashSet<Guid>();
        var ancestors = new List<Guid>();
        for (Guid? current = parentId; current is { } id; current = await UpAsync(id).ConfigureAwait(false))
        {
            if (id == entry.Id)
            {
                // A changeset's move was checked when it was made (drafted), so a loop found as it publishes formed across layers.
                throw await TreeCycles.RefusalAsync(ctx, entry.Id, ancestors, layer, publishing: layer is not null && !drafted, ct).ConfigureAwait(false);
            }
            if (!seen.Add(id))
            {
                break;
            }
            ancestors.Add(id);
        }
        if (createdHere && toAnotherParent && !ctx.MovesUnderCreatedParents)
        {
            throw Fail.Validation(ValidationReason.NotAllowedChild, "The parent can't hold this page",
                $"The new parent '{parentId}' was created in this changeset and isn't published yet, so pages can't be moved under it.",
                "Publish it first, or create the page under it in this changeset.",
                errors: [new ProblemError("/parent", "notAllowedChild", "The parent was created in this changeset and isn't published yet")]);
        }

        async ValueTask<Guid?> UpAsync(Guid id)
        {
            if (layerParents is not null && layerParents.TryGetValue(id, out var recorded))
            {
                return recorded;
            }
            var (placed, parent) = await state.ParentAsync(id, ct).ConfigureAwait(false);
            return placed || !drafted ? parent : (await ctx.Content.GetDraftPlaceAsync(id, ct).ConfigureAwait(false))?.ParentId;
        }
    }

    /// <summary>
    /// The drafted pages a publish projects again after writing its published state, and what it reads to find them: the
    /// parents whose drafted children follow it (<see cref="Parents"/>) and the types whose routed drafts follow a moved
    /// anchor (<see cref="AnchoredTypes"/>). <see cref="Drafted"/> are those locked before the first write, when there
    /// are any; the rest are read under the draft-routes lock just before projecting them. <see cref="AffectsDrafts"/> is
    /// whether what the publish changes can move other entries' drafted documents or routes (a path, place, mount,
    /// reference prefix or effective visibility changes, or a tree page goes live or comes down): only then does it take
    /// the draft-routes lock exclusively.
    /// </summary>
    internal sealed record PublishDrafts(IReadOnlyCollection<Guid> Drafted, IReadOnlyCollection<Guid> Parents, IReadOnlyCollection<string> AnchoredTypes, bool AffectsDrafts)
    {
        public bool ReadsDrafts => Parents.Count > 0 || AnchoredTypes.Count > 0;

        /// <summary>Reads the drafted pages again (under the draft-routes lock, when the caller takes it): pages drafted
        /// under the parents and entries of the anchored types.</summary>
        public async ValueTask<IReadOnlyCollection<Guid>> ReadAsync(OperationContext ctx, CancellationToken ct)
        {
            var drafted = new HashSet<Guid>(Drafted);
            if (AnchoredTypes.Count > 0)
            {
                drafted.UnionWith(await ctx.Content.GetDraftedEntriesAsync(null, AnchoredTypes, ct).ConfigureAwait(false));
            }
            if (Parents.Count > 0)
            {
                drafted.UnionWith(await ctx.Content.GetDraftedChildrenAsync(Parents, ct).ConfigureAwait(false));
            }
            return drafted;
        }
    }

    /// <summary>
    /// Locks the stored descendants of every tree page whose path the publish changes: their routes and documents are
    /// rewritten with it. Call it after validating and before the transaction's first write (entry locks must precede
    /// writes, ADR 0022). Returns the drafted pages to project again after the writes: those below a moved anchor, and
    /// those drafted under a page whose path or effective visibility may change, or under one of its descendants. When
    /// <see cref="OperationContext.EntriesLocked"/> (a plan's or schema's entries were locked up front), the drafted
    /// pages are not entry-locked here: they are read again under the draft-routes lock and projected without one.
    /// </summary>
    public static async ValueTask<PublishDrafts> LockSubtreesAsync(OperationContext ctx, IReadOnlyList<EntryOutcome> outcomes, CancellationToken ct)
    {
        var locked = outcomes.Select(o => o.After.Entry.Id).ToHashSet();
        var more = new SortedSet<Guid>();
        var pages = outcomes.Where(o => o.After.Type.IsPage).ToList();
        var trees = pages.Where(o => o.After.Type.IsTreePage).ToList();
        var routes = await ctx.Content.GetEntryRoutesAsync([.. pages.Select(o => o.After.Entry.Id).Distinct()], ct).ConfigureAwait(false);
        var effective = await EffectiveChangedAsync(ctx, trees, ct).ConfigureAwait(false);
        // Pages drafted under these aren't placed there, so no subtree has them: below a page whose effective visibility
        // changes, or whose paths change (it moves, or goes live: a page a layer creates or moves under it takes its parent's
        // path there, #195).
        var parents = new HashSet<Guid>(effective);
        var changing = new List<(EntryOutcome Outcome, bool Moves, bool Gains)>();
        foreach (var outcome in trees)
        {
            var stored = routes[outcome.After.Entry.Id].ToList();
            // A page whose own visibility changes, or that moves under another parent, recomputes its subtree's effective visibility.
            var visibility = effective.Contains(outcome.After.Entry.Id) || outcome.After.Entry.Visibility != outcome.Before.Entry.Visibility ||
                (outcome.Plan.Move is { } move && outcome.Before.Placement is { } placed && move.ParentId != placed.ParentId);
            var moves = stored.Count > 0 && !stored.All(s => outcome.Routes.Any(r => r.Kind == s.Kind && r.SiteId == s.SiteId && r.Locale == s.Locale && r.Path == s.Path));
            var gains = outcome.CanonicalRoutes.Any(r => !stored.Any(s => s.Kind == RouteRow.Canonical && r.SiteId == s.SiteId && r.Locale == s.Locale && r.Path == s.Path));
            if (visibility || moves || gains)
            {
                changing.Add((outcome, moves, gains));
            }
        }
        // Subtrees are placements: a page that isn't placed yet (it goes live for the first time, or again) has none below it,
        // so a changeset of new pages reads no subtree per page, and those of the others are read together.
        var subtrees = await ctx.Content.GetSubtreesAsync([.. changing.Where(c => c.Outcome.Before.Placement is not null).Select(c => c.Outcome.After.Entry.Id)], ct)
            .ConfigureAwait(false);
        foreach (var (outcome, moves, gains) in changing)
        {
            var subtree = subtrees[outcome.After.Entry.Id];
            more.UnionWith(subtree.Where(id => !locked.Contains(id)));
            // One that isn't live shows its own visibility to the drafts below it, though its effective one stays the last it was live with.
            if (moves || gains || outcome.After.Entry.Visibility != outcome.Before.Entry.Visibility)
            {
                parents.Add(outcome.After.Entry.Id);
            }
            if (moves || gains || effective.Contains(outcome.After.Entry.Id))
            {
                parents.UnionWith(subtree);
            }
        }
        // Drafted pages below a moved anchor get their draft documents and routes projected again, in every layer.
        var anchoredTypes = AnchoredTypes(ctx, outcomes);
        var drafted = new HashSet<Guid>();
        if (!ctx.EntriesLocked)
        {
            if (anchoredTypes.Count > 0)
            {
                drafted.UnionWith(await ctx.Content.GetDraftedEntriesAsync(null, anchoredTypes, ct).ConfigureAwait(false));
            }
            drafted.UnionWith(await ctx.Content.GetDraftedChildrenAsync(parents, ct).ConfigureAwait(false));
            more.UnionWith(drafted.Where(id => !locked.Contains(id)));
            await ctx.Content.LockEntriesAsync([.. more], ct).ConfigureAwait(false);
        }
        // Whether a page goes live, comes down or changes its path: its published routes differ from those it will have.
        var changesRoutes = pages.Any(o =>
        {
            var stored = routes[o.After.Entry.Id].ToList();
            var moves = stored.Count > 0 && !stored.All(s => o.Routes.Any(r => r.Kind == s.Kind && r.SiteId == s.SiteId && r.Locale == s.Locale && r.Path == s.Path));
            var gains = o.CanonicalRoutes.Any(r => !stored.Any(s => s.Kind == RouteRow.Canonical && r.SiteId == s.SiteId && r.Locale == s.Locale && r.Path == s.Path));
            return moves || gains;
        });
        // What the publish changes that other entries' drafts derive from: a page's path, place or effective visibility,
        // or going live or coming down; a moved reference or mount anchor; a reference-prefix source or mount settings
        // (whose values can move others' paths); or a tree move to another place.
        var affectsDrafts = changesRoutes || parents.Count > 0 || anchoredTypes.Count > 0
            || outcomes.Any(o => DraftProjection.IsReferencePrefixSource(ctx.Schema, o.After.Type))
            || outcomes.Any(o => o.After.Type.IsSingleton && ctx.Schema.Types.Any(t => t.Route?.Mount is { } mount && mount.SettingsType == o.After.Type.Key))
            || outcomes.Any(o => o.After.Type.IsTreePage && o.Plan.Move is not null);
        return new PublishDrafts(drafted, parents, anchoredTypes, affectsDrafts);
    }

    /// <summary>The publish's tree pages whose effective visibility it changes, as <see cref="WriteAsync"/> will compute it.</summary>
    private static async ValueTask<HashSet<Guid>> EffectiveChangedAsync(OperationContext ctx, IReadOnlyList<EntryOutcome> trees, CancellationToken ct)
    {
        var after = trees.ToDictionary(o => o.After.Entry.Id, o => o.After);
        var stored = await ctx.Content.GetEffectiveVisibilitiesAsync(
            [.. trees.Select(o => ParentOf(o.After)).OfType<Guid>().Where(id => !after.ContainsKey(id)).Distinct()], ct).ConfigureAwait(false);
        var computed = new Dictionary<Guid, string>();
        return [.. trees.Where(o => Compute(o.After) != o.Before.Entry.EffectiveVisibility).Select(o => o.After.Entry.Id)];

        // A page that will be live is placed under its parent, whether or not it is now (the first time, or again after it was taken down).
        Guid? ParentOf(LoadedEntry page) => Placed(ctx, page) ? page.CurrentParent : null;

        string Compute(LoadedEntry page)
        {
            // Up to the first page known already, then down. Validation refused loops of parents first (CheckMoveAsync); a
            // page met again on the way up stops the walk all the same.
            var climbed = new List<LoadedEntry>();
            var met = new HashSet<Guid>();
            string? effective = null;
            for (var at = page; at is not null && !computed.TryGetValue(at.Entry.Id, out effective) && met.Add(at.Entry.Id);)
            {
                climbed.Add(at);
                var parent = ParentOf(at);
                at = parent is { } id ? after.GetValueOrDefault(id) : null;
                effective = at is null && parent is { } above ? stored.GetValueOrDefault(above) : null;
            }
            for (var i = climbed.Count - 1; i >= 0; i--)
            {
                computed[climbed[i].Entry.Id] = effective = Visibilities.Effective(climbed[i].Type, climbed[i].Entry.Visibility, effective).Encoded;
            }
            return effective!;
        }
    }

    /// <summary>The page types whose routes hang off an anchor the publish moves.</summary>
    private static List<string> AnchoredTypes(OperationContext ctx, IReadOnlyList<EntryOutcome> outcomes)
    {
        var keys = outcomes.SelectMany(o => o.MovedAnchors).Select(a => a.AnchorKey).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return keys.Count == 0 ? [] : [.. ctx.Schema.Types.Where(t => t.Route?.AnchorKey is { } key && keys.Contains(key)).Select(t => t.Key)];
    }

    /// <summary>
    /// The whole pipeline for a change made now (not through a changeset): after-states, validation against the future
    /// state and every scheduled changeset, subtree locks, then the writes.
    /// </summary>
    /// <param name="rerouted">The types and sites a schema plan recomputes the routes of, when it is one (<see cref="ChangesetPublishing.GuardScheduledAsync"/>).</param>
    /// <param name="earlier">What the plan's own anchor moves found (<see cref="Routing.MoveAnchorAsync"/>).</param>
    /// <param name="problems">
    /// For entries published together (<c>entries.publish</c> with <c>with</c>): collects each entry's refusals and problems, instead of
    /// throwing the first. With any in it, some of them from before the call perhaps, nothing is written and nothing returned. What isn't
    /// about one of the entries (a scheduled changeset they would break) is thrown.
    /// </param>
    public static async ValueTask<List<EntryPublication>> RunAsync(OperationContext ctx, IReadOnlyList<EntryPlan> plans, CancellationToken ct,
        ChangesetPublishing.Rerouted? rerouted = null, IReadOnlyList<RouteRow>? earlier = null, ICollection<ChangesetProblem>? problems = null)
    {
        var outcomes = Prepare(ctx, plans, null);
        var baseline = new FutureState(ctx) { Reroutes = rerouted is not null };
        var state = baseline.Clone();
        if (problems is null)
        {
            // Where the environment policy needs a person's approval, a change made now has nothing to approve: it goes
            // through a changeset (schema actions recomputing routes are Aronia's own and need none).
            ChangesetReviews.EnsureDirectAllowed(ctx, plans.Where(p => !p.Reroute).Select(p => p.Before.Entry));
            // Grant limits: every entry where the publish leaves it, and a moved page where it was (ADR 0033).
            await EntryLimits.RequirePublishAsync(ctx, outcomes, ct).ConfigureAwait(false);
            await ValidateAsync(ctx, state, outcomes, null, ct).ConfigureAwait(false);
            await CheckWideningAsync(ctx, state, outcomes, ct).ConfigureAwait(false);
            await Publishing.WarnReferencesNotLiveAsync(ctx, state, outcomes, ct).ConfigureAwait(false);
            await Publishing.WarnPicturesWithoutTextAsync(ctx, state, outcomes, ct).ConfigureAwait(false);
        }
        else if (!await CheckTogetherAsync(ctx, state, outcomes, problems, ct).ConfigureAwait(false))
        {
            return [];
        }
        var endTimesChanged = plans.Any(p => p.PublishUntilChanges.Any(c => c.Value is not null));
        await ChangesetPublishing.GuardScheduledAsync(ctx, await ctx.Content.GetScheduledChangesetsAsync(ct).ConfigureAwait(false), state, baseline, ct, rerouted,
            endTimesChanged).ConfigureAwait(false);
        await ObservePlacesAsync(ctx, state, outcomes, ct).ConfigureAwait(false);
        return await PublishFinalization.FinalizeDirectAsync(ctx, outcomes, ct, earlier: earlier).ConfigureAwait(false);
    }

    /// <summary>The entries the environment policy needs a person's approval for, each on its own, and then all of them (a policy of the host's may look at them together).</summary>
    private static void CollectNeedingApproval(OperationContext ctx, IReadOnlyList<EntryOutcome> outcomes, ICollection<ChangesetProblem> problems)
    {
        var before = problems.Count;
        foreach (var entry in outcomes.Select(o => o.Before.Entry))
        {
            try
            {
                ChangesetReviews.EnsureDirectAllowed(ctx, [entry]);
            }
            catch (ProblemException ex) when (ex.Problem.Reason == "approvalRequired")
            {
                problems.Add(new ChangesetProblem(entry.Id, ex.Problem));
            }
        }
        if (problems.Count == before)
        {
            ChangesetReviews.EnsureDirectAllowed(ctx, outcomes.Select(o => o.Before.Entry));
        }
    }

    /// <summary>
    /// The checks of entries published together, those one entry gets, against one future state: collects the problems of each. An entry
    /// the actor may not publish has that refusal alone; one that needs an approval has its problems too, which an approval doesn't
    /// solve. False when there are any.
    /// </summary>
    private static async ValueTask<bool> CheckTogetherAsync(OperationContext ctx, FutureState state, IReadOnlyList<EntryOutcome> outcomes,
        ICollection<ChangesetProblem> problems, CancellationToken ct)
    {
        CollectNeedingApproval(ctx, outcomes, problems);
        var refused = await EntryLimits.RefusedPublishesAsync(ctx, outcomes, ct).ConfigureAwait(false);
        foreach (var (entry, refusal) in refused)
        {
            problems.Add(new ChangesetProblem(entry, refusal));
        }
        var found = new List<ChangesetProblem>();
        await ValidateAsync(ctx, state, outcomes, null, ct, found).ConfigureAwait(false);
        // Noted before anything is refused: where an approval is needed, the refusal is the only answer that can carry them.
        await Publishing.WarnReferencesNotLiveAsync(ctx, state, outcomes, ct).ConfigureAwait(false);
        await Publishing.WarnPicturesWithoutTextAsync(ctx, state, outcomes, ct).ConfigureAwait(false);
        var denied = refused.Select(r => (Guid?)r.Entry).ToHashSet();
        foreach (var problem in found.Where(p => !denied.Contains(p.Entry)))
        {
            problems.Add(problem);
        }
        if (problems.Count > 0)
        {
            return false;
        }
        try
        {
            await CheckWideningAsync(ctx, state, outcomes, ct).ConfigureAwait(false);
        }
        catch (ProblemException ex) when (!Fail.IsBusy(ex))
        {
            // Asked again of each, to say which entry it is about.
            foreach (var outcome in outcomes)
            {
                try
                {
                    await CheckWideningAsync(ctx, state, [outcome], ct).ConfigureAwait(false);
                }
                catch (ProblemException own) when (!Fail.IsBusy(own))
                {
                    problems.Add(new ChangesetProblem(outcome.After.Entry.Id, own.Problem));
                }
            }
            if (problems.Count == 0)
            {
                throw;
            }
            return false;
        }
        return true;
    }

    /// <summary>
    /// Whoever publishes a change that makes an entry more public (its effective visibility widens against what is
    /// published now: its own visibility, a move into a more public section, a changeset's recorded value that has become
    /// wider since it was recorded) needs <c>content.visibility</c> (docs/spec/09-security.md#visibility-m20); the pages
    /// under it widen only with it. One that was taken down is compared with what it was last live with, so taking it down,
    /// moving it and publishing it again asks the same as moving it; one that was never live widens nothing. With grant limits, it needs it where each widening entry will be. The widening entries are observed, so a confirm token from the dry run binds to them.
    /// Asked of a publish, and of scheduling one (not of a simulation, which validates other changesets as the actor's).
    /// </summary>
    /// <param name="before">The state it is published over, when that isn't what is published now (scheduled changesets due before it).</param>
    public static async ValueTask CheckWideningAsync(OperationContext ctx, FutureState state, IReadOnlyList<EntryOutcome> outcomes, CancellationToken ct, FutureState? before = null)
    {
        var widening = new List<(Guid Entry, VisibilityRule Before, VisibilityRule After)>();
        var widened = new List<EntryOutcome>();
        var effective = new Dictionary<Guid, string>();
        foreach (var outcome in outcomes)
        {
            var live = state.LiveKeys(outcome.Before).Count > 0;
            if ((!live && !outcome.Before.WasEverLive) || state.LiveKeys(outcome.After).Count == 0)
            {
                continue; // nobody ever read it, or nobody will
            }
            var was = before is null || !live ? VisibilityRule.Parse(outcome.Before.Entry.EffectiveVisibility)
                : await before.EffectiveVisibilityAsync(outcome.Before.Entry.Id, ct).ConfigureAwait(false);
            var after = VisibilityRule.Parse(await EffectiveAfterAsync(state, outcome.After, effective, ct).ConfigureAwait(false));
            if (after.Widens(was))
            {
                widening.Add((outcome.After.Entry.Id, was, after));
                widened.Add(outcome);
            }
        }
        if (widening.Count == 0)
        {
            return;
        }
        ctx.ObservePlanned("widens", string.Join(";", widening.OrderBy(w => w.Entry).Select(w => $"{w.Entry}:{w.Before.Encoded}>{w.After.Encoded}")));
        Visibilities.RequirePermissionToWiden(ctx, "Publishing it", widening.Count);
        // Grant limits: content.visibility where each widening entry will be (ADR 0033).
        await EntryLimits.RequireWideningAsync(ctx, widened, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Observes what the publish does to where entries are, as validation planned it, so a confirm token binds to it and not only to
    /// the entries' revisions, which don't change when a page, or one above it, is moved, or when one above it changes its address or
    /// visibility. An entry that goes live: its parent and its own key among its siblings, its addresses, and its effective visibility.
    /// An entry that is taken down: its parent and the addresses that go. A sibling's move changes none of it. Pages of which only the
    /// routes are recomputed (a schema plan) are left out. Validation has read all of this, so it adds no read per entry.
    /// </summary>
    public static async ValueTask ObservePlacesAsync(OperationContext ctx, FutureState state, IReadOnlyList<EntryOutcome> outcomes, CancellationToken ct)
    {
        foreach (var outcome in outcomes.Where(o => o.Plan.Unpublish.Count > 0 || o.Plan.Lifecycle == "deleted"))
        {
            var id = outcome.After.Entry.Id;
            var kept = outcome.Routes.Select(r => (r.SiteId, r.Locale, r.Path)).ToHashSet();
            IReadOnlyList<RouteRow> stored = outcome.Before.Type.IsPage ? await state.StoredRoutesAsync(id, ct).ConfigureAwait(false) : [];
            ctx.ObservePlanned($"gone:{id}", string.Join(";", stored.Where(r => !kept.Contains((r.SiteId, r.Locale, r.Path)))
                .Select(r => $"{r.SiteId}:{r.Locale}:{r.Kind}:{r.Path}").Order(StringComparer.Ordinal)
                .Prepend(outcome.Before.Type.IsTreePage ? $"{outcome.Before.CurrentParent}" : "")));
        }
        // What only loses a locale stays where it is.
        var placed = outcomes.Where(o => !o.Plan.OnlyReroutes && state.LiveKeys(o.After).Count > 0 &&
            (o.Plan.Unpublish.Count == 0 || o.Plan.Publish.Count > 0 || o.Plan.Move is not null || o.Plan.Visibility is not null)).ToList();
        var effective = new Dictionary<Guid, string>();
        foreach (var after in placed.Select(o => o.After))
        {
            await EffectiveAfterAsync(state, after, effective, ct).ConfigureAwait(false);
        }
        foreach (var outcome in placed)
        {
            var after = outcome.After;
            // A plan that publishes chose the keys of the pages it creates and moves in this call, from the siblings there are now (and the
            // time, for one placed last): the token binds to its steps instead, and to the content of a changeset that was there before.
            var key = ctx.ObservationsSealed && (outcome.Plan.Create || outcome.Plan.Move is not null) ? null
                : after.Placement?.SortKey ?? after.Created?.SortKey ?? after.Created?.Order;
            ctx.ObservePlanned($"place:{after.Entry.Id}", string.Join(";",
                outcome.Routes.Select(r => $"{r.SiteId}:{r.Locale}:{r.Kind}:{r.Path}").Order(StringComparer.Ordinal)
                    .Prepend($"{(after.Type.IsTreePage ? $"{after.CurrentParent}:{key}" : "")}:{effective[after.Entry.Id]}")));
        }
    }

    /// <summary>
    /// The effective visibility a published entry will have, kept in <paramref name="effective"/> with those of the pages above it.
    /// <see cref="FutureState.EffectiveVisibilityAsync"/> climbs placements alone, and a page that goes live for the first time, or again,
    /// has only its drafted place yet.
    /// </summary>
    private static async ValueTask<string> EffectiveAfterAsync(FutureState state, LoadedEntry after, Dictionary<Guid, string> effective, CancellationToken ct)
    {
        // Up to the first page that isn't published here, then down.
        var climbed = new Stack<LoadedEntry>();
        var met = new HashSet<Guid>();
        string? above = null;
        for (LoadedEntry? at = after; at is not null && met.Add(at.Entry.Id);)
        {
            if (effective.TryGetValue(at.Entry.Id, out above))
            {
                break;
            }
            climbed.Push(at);
            if (!at.Type.IsTreePage || at.CurrentParent is not { } parent)
            {
                break;
            }
            at = state.Get(parent);
            if (at is null)
            {
                above = (await state.EffectiveVisibilityAsync(parent, ct).ConfigureAwait(false)).Encoded;
            }
        }
        while (climbed.TryPop(out var page))
        {
            above = effective[page.Entry.Id] = Visibilities.Effective(page.Type, page.Visibility, above).Encoded;
        }
        return effective[after.Entry.Id];
    }

    /// <summary>A publish with unresolved conflict markers fails: someone must decide which value to keep.</summary>
    private static void CheckConflicts(Guid entryId, IReadOnlyList<PartState> parts)
    {
        var conflicts = parts
            .SelectMany(p => (p.Draft?.Conflicts ?? []).OfType<JsonObject>().Select(m => (Part: p, Marker: m)))
            .ToList();
        if (conflicts.Count == 0)
        {
            return;
        }
        var fields = new JsonArray();
        foreach (var (part, marker) in conflicts)
        {
            fields.Add((JsonNode)new JsonObject
            {
                ["entry"] = entryId.ToString(),
                ["locale"] = part.IsInvariant ? null : part.Locale,
                ["field"] = marker["field"]?.DeepClone(),
                ["current"] = marker["theirs"]?.DeepClone(),
                ["yours"] = marker["mine"]?.DeepClone(),
            });
        }
        var names = conflicts.Select(c => $"'{(string?)c.Marker["field"]}'" + (c.Part.IsInvariant ? "" : $" ({c.Part.Locale})")).Distinct().ToList();
        throw Fail.Conflict(ConflictReason.FieldConflict,
            $"{string.Join(", ", names)} of '{entryId}' changed in published content, or in a changeset the entry was moved out of, to a different value than the draft's.",
            "Resolve each conflict (drafts.resolveConflicts: keep yours, take the other value, or set a new one), then publish again.",
            [.. conflicts.Select(c => new ProblemError("/fields/" + (string?)c.Marker["field"], "fieldConflict", "Changed on both sides")
            {
                Entry = entryId,
                Locale = c.Part.IsInvariant ? null : c.Part.Locale,
            })],
            new JsonObject { ["fields"] = fields });
    }

    /// <summary>
    /// Tree pages in the order their placements are written: those with a key of their own first (placed, or put after or
    /// before a sibling), then those that go after their siblings, in the order their changeset created them (a page moved
    /// there without a position first, then by id), as the preview stack's tree orders them.
    /// </summary>
    private static List<EntryOutcome> AppendOrder(IReadOnlyList<EntryOutcome> outcomes) =>
    [
        .. outcomes.OrderBy(o => Appends(o.After) ? 1 : 0)
            .ThenBy(o => PlacementRequest.AppendKey(o.After.Entry.Id, o.After.Created is { } c && c.Parent == o.After.CurrentParent ? c.Order : null), StringComparer.Ordinal),
    ];

    private static bool Appends(LoadedEntry entry) =>
        entry.Placement is not { SortKey.Length: > 0 } && entry.Created is not { SortKey.Length: > 0 };

    /// <summary>The outcomes by how far below the others they are, in the order given within a level; a loop of parents starts at its first page.</summary>
    private static List<EntryOutcome> ParentsFirst(IReadOnlyList<EntryOutcome> outcomes)
    {
        var ids = outcomes.Select(o => o.After.Entry.Id).ToHashSet();
        var children = outcomes.ToLookup(o => o.After.CurrentParent is { } parent && ids.Contains(parent) ? parent : (Guid?)null);
        var levels = new Dictionary<Guid, int>();
        var next = 0;
        void Below(IEnumerable<EntryOutcome> top)
        {
            for (var level = top.Where(o => levels.TryAdd(o.After.Entry.Id, next)).ToList(); level.Count > 0;
                level = [.. level.SelectMany(o => children[o.After.Entry.Id]).Where(o => levels.TryAdd(o.After.Entry.Id, next))])
            {
                next++;
            }
        }
        Below(children[null]);
        foreach (var outcome in outcomes)
        {
            if (!levels.ContainsKey(outcome.After.Entry.Id))
            {
                Below([outcome]);
            }
        }
        return [.. outcomes.OrderBy(o => levels[o.After.Entry.Id])];
    }

    /// <summary>
    /// Writes a validated publish; its entries (and moved subtrees) are already locked. Tree pages go first, parents
    /// before children, then other entries; then the mounts are brought in line, then the other pages (whose routes hang
    /// off the mounts), then the anchors again. Returns what was written per entry, in the outcomes' order.
    /// </summary>
    public static async ValueTask<List<EntryPublication>> WriteAsync(OperationContext ctx, IReadOnlyList<EntryOutcome> outcomes, Guid? changesetId,
        PublishDrafts lockedDrafts, CancellationToken ct, IReadOnlyList<RouteRow>? earlier = null, IReadOnlyDictionary<Guid, PublishParty>? parties = null)
    {
        // The confirmation policy asks about operations that change published state.
        ctx.ChangedPublishedState = true;
        // Only a publish itself, not a simulation of another changeset, warns that a carried-only language is left out.
        MatchedWrites.WarnSkipped(ctx, outcomes);
        // Every publish writes shared publishing state (versions, lifecycle, visibility, placement, routes): approved
        // changesets holding these entries or their tree descendants are checked for stale approvals when it ends.
        ctx.RecordSharedStateChange(outcomes.Select(o => o.After.Entry.Id));
        // Everything the publish is bound to was read while preparing and validating it. From here on it reads what it
        // wrote itself (a parent it just published, with new version ids), which a dry run and its real call can't share.
        ctx.SealObservations();

        // What the writes read about each entry, read for all of them before the first write (docs/perf/v1.md): nothing
        // below reads it again, and the writes are held back and sent in batches (in order, before any other read).
        var ids = outcomes.Select(o => o.After.Entry.Id).ToList();
        var parents = outcomes.Select(o => o.After.CurrentParent).Concat(outcomes.Select(o => o.Before.CurrentParent)).OfType<Guid>().Distinct().ToList();
        var tree = outcomes.Where(o => o.After.Type.IsTreePage && o.After.Entry.SiteId is not null).ToList();
        var writes = new PublishWrites(await ctx.Content.GetPublishInputsAsync(ids, changesetId, parents, SiblingProbes(tree), ct).ConfigureAwait(false), [.. ids, .. parents],
            outcomes.Where(o => o.After.Type.IsTreePage).ToDictionary(o => o.After.Entry.Id, o => o.After.CurrentParent));
        foreach (var (id, effective) in await ctx.Content.GetEffectiveVisibilitiesAsync([.. parents.Where(p => !ids.Contains(p))], ct).ConfigureAwait(false))
        {
            writes.Effective[id] = effective;
        }
        foreach (var outcome in outcomes)
        {
            writes.Effective[outcome.After.Entry.Id] = outcome.Before.Entry.EffectiveVisibility;
        }
        // The tree pages that keep their key hold it before any page is placed among them (docs/spec/03-content-model.md#entries).
        foreach (var outcome in tree.Where(o => Placed(ctx, o.After)))
        {
            if (Request(outcome.After, writes.Inputs.Placements.GetValueOrDefault(outcome.After.Entry.Id)) is { Kind: PlacementKind.Keep } keep)
            {
                writes.Placer.Keep(outcome.After.Entry.SiteId!, outcome.After.CurrentParent, keep.Key);
            }
        }
        var existing = outcomes.ToDictionary(o => o.After.Entry.Id, o => o.After.Type.IsPage ? (IReadOnlyList<RouteRow>)[.. writes.Inputs.Routes[o.After.Entry.Id]] : []);
        // Tree pages' descendant routes move together, before any entry writes: a non-moving page below two pages that
        // both change belongs to the nearer one, and the others leave its subtree alone (#263).
        var (movedDescendants, movedFallbacks, movedIn, descendantHistory) = await MoveDescendantsAsync(ctx, tree, writes, existing, ct).ConfigureAwait(false);
        // The entries that link to them show their old addresses.
        var movedReferrers = await Visibilities.ReferrersAsync(ctx, [.. movedDescendants.Values.Concat(movedFallbacks.Values).SelectMany(m => m).Distinct()], ct).ConfigureAwait(false);
        // Reference prefixes the publish's pages leave: removed at the end when nothing is below them any more.
        var released = existing.Values.SelectMany(r => r)
            .Where(r => r.AnchorEntryId is not null && r.AnchorKey?.StartsWith("ref:", StringComparison.Ordinal) == true)
            .Select(r => (r.SiteId, r.Locale, r.AnchorKey!, r.AnchorEntryId!.Value))
            .ToList();

        // Read before the mounts move: one that moves back over a path it had removes the prefix redirect there.
        var earlierPaths = await Routing.EarlierPathsAsync(ctx, outcomes, existing, ct).ConfigureAwait(false);
        earlierPaths.AddRange(earlier ?? []);

        ctx.Content.DeferWrites();
        try
        {
            var written = new Dictionary<Guid, EntryPublication>();
            var history = new List<RouteHistoryRow>(descendantHistory);
            var first = ParentsFirst(AppendOrder([.. outcomes.Where(o => o.After.Type.IsTreePage)])).Concat(outcomes.Where(o => !o.After.Type.IsPage)).ToList();
            foreach (var outcome in first)
            {
                written[outcome.After.Entry.Id] = await WriteEntryAsync(ctx, outcome, existing[outcome.After.Entry.Id],
                    parties?.GetValueOrDefault(outcome.After.Entry.Id) ?? PublishParty.For(ctx, changesetId), writes, movedDescendants, movedFallbacks, movedReferrers, ct).ConfigureAwait(false);
                history.AddRange(written[outcome.After.Entry.Id].History);
            }
            var sites = outcomes.Select(o => o.After.Entry.SiteId).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
            var mounts = await Routing.SyncAnchorsAsync(ctx, sites, [], [], earlierPaths, ct).ConfigureAwait(false);
            foreach (var outcome in outcomes.Where(o => o.After.Type.IsPage && !o.After.Type.IsTreePage))
            {
                written[outcome.After.Entry.Id] = await WriteEntryAsync(ctx, outcome, existing[outcome.After.Entry.Id],
                    parties?.GetValueOrDefault(outcome.After.Entry.Id) ?? PublishParty.For(ctx, changesetId), writes, movedDescendants, movedFallbacks, movedReferrers, ct).ConfigureAwait(false);
                history.AddRange(written[outcome.After.Entry.Id].History);
            }
            var prefixes = await Routing.SyncAnchorsAsync(ctx, sites, ids, released, earlierPaths, ct).ConfigureAwait(false);

            // The same for the descendants that moved with them: a redirect where a page showed a fallback's content is gone too.
            foreach (var ((site, locale), moved) in movedIn)
            {
                await ctx.Content.DeleteSupersededRedirectsAsync(site, locale, moved, ct).ConfigureAwait(false);
            }
            // And for the pages below the mounts and reference prefixes that moved.
            foreach (var anchor in mounts.Concat(prefixes))
            {
                await ctx.Content.DeleteSupersededRedirectsBelowAsync(anchor, ct).ConfigureAwait(false);
            }
            // One history redirect per path the publish left, for the page served there before it, and none over a live
            // canonical or fallback route now; earlier-prefix candidates are decided in the same place.
            await Routing.WriteHistoryAsync(ctx, [.. history, .. earlierPaths.Select(Routing.ToHistoryRow)], ct).ConfigureAwait(false);

            // Effective visibility down the tree: the placed subtrees of pages whose effective visibility changed (their
            // descendants were locked with the subtrees, LockSubtreesAsync).
            var cascaded = new List<Guid>();
            foreach (var site in writes.EffectiveChanged.GroupBy(id => written[id].After.Entry.SiteId))
            {
                var (changed, cascadeTags) = await Visibilities.CascadeAsync(ctx, [.. site], writes.Effective, written.Keys.ToHashSet(), site.Key, changesetId, ct).ConfigureAwait(false);
                cascaded.AddRange(changed);
                if (cascadeTags.Count > 0)
                {
                    // On the publication of the page the subtree hangs off, so a changeset's publish carries them too.
                    var root = written[site.First()];
                    written[root.EntryId] = root with { CacheTags = [.. root.CacheTags.Concat(cascadeTags).Distinct(StringComparer.Ordinal)] };
                }
            }

            // Draft documents and routes, projected again once everything is written: the published entries (their drafts
            // were consumed or rebased), descendants that moved with a page or whose visibility followed one, and the drafted
            // pages below a moved anchor or under a page whose visibility changed. The drafted pages are read again under
            // the draft-routes lock: one written meanwhile takes that lock shared, so it either committed before this read
            // (and is projected here from the published state just written) or waits until after the commit and derives
            // from the published state this publish leaves. No entry lock is taken for them here.
            var drafted = lockedDrafts.Drafted;
            if (lockedDrafts.AffectsDrafts)
            {
                await ctx.Content.LockDraftRoutesAsync(null, ct).ConfigureAwait(false);
                if (lockedDrafts.ReadsDrafts)
                {
                    drafted = await lockedDrafts.ReadAsync(ctx, ct).ConfigureAwait(false);
                }
            }
            var refresh = new SortedSet<Guid>(written.Values.SelectMany(w => w.Moved));
            refresh.UnionWith(cascaded);
            refresh.UnionWith(drafted);
            await DraftProjection.RefreshAsync(ctx, [.. first.Concat(outcomes.Where(o => o.After.Type.IsPage && !o.After.Type.IsTreePage)).Select(o => o.After.Entry.Id),
                .. refresh.Where(id => !written.ContainsKey(id))], ct, lockDraftRoutes: false, publishing: changesetId).ConfigureAwait(false);
            await ctx.Content.FlushWritesAsync(ct).ConfigureAwait(false);
            return [.. outcomes.Select(o => written[o.After.Entry.Id])];
        }
        catch
        {
            // What was held back still goes first if the transaction goes on (it normally rolls back).
            ctx.Content.DeferWrites(false);
            throw;
        }
    }

    /// <summary>
    /// Moves the descendant routes of every tree page whose own path changes, before the publish writes its entries. Each
    /// call leaves the subtrees of the publish's other tree pages below it alone: their own call moves what is below them.
    /// Returns the entries whose canonical routes moved, by the page they moved with and by site and locale, and by page also those that moved
    /// where they show a fallback's content.
    /// </summary>
    private static async ValueTask<(Dictionary<Guid, SortedSet<Guid>> ByPage, Dictionary<Guid, SortedSet<Guid>> Fallbacks, Dictionary<(string Site, string Locale), List<Guid>> ByLocale,
        List<RouteHistoryRow> History)> MoveDescendantsAsync(
        OperationContext ctx, IReadOnlyList<EntryOutcome> tree, PublishWrites writes, IReadOnlyDictionary<Guid, IReadOnlyList<RouteRow>> existing, CancellationToken ct)
    {
        var movedBy = new Dictionary<Guid, SortedSet<Guid>>();
        var fallbacksBy = new Dictionary<Guid, SortedSet<Guid>>();
        var movedIn = new Dictionary<(string Site, string Locale), List<Guid>>();
        var history = new List<RouteHistoryRow>();
        var placed = tree.Select(o => (Entry: o.After.Entry.Id, Placement: writes.Inputs.Placements.GetValueOrDefault(o.After.Entry.Id)))
            .Where(p => p.Placement is not null)
            .OrderBy(p => p.Placement!.TreePath, StringComparer.Ordinal)
            .ToList();
        // Each placed outcome's nearest placed ancestor among the outcomes leaves its subtree out of that ancestor's move.
        var exclusionsBy = new Dictionary<Guid, List<Guid>>();
        var ancestors = new List<(string TreePath, Guid Entry)>();
        foreach (var (other, placement) in placed)
        {
            var path = placement!.TreePath;
            while (ancestors.Count > 0 && !path.StartsWith(ancestors[^1].TreePath + "/", StringComparison.Ordinal))
            {
                ancestors.RemoveAt(ancestors.Count - 1);
            }
            if (ancestors.Count > 0)
            {
                if (!exclusionsBy.TryGetValue(ancestors[^1].Entry, out var children))
                {
                    exclusionsBy[ancestors[^1].Entry] = children = [];
                }
                children.Add(other);
            }
            ancestors.Add((path, other));
        }
        var expiry = Routing.RedirectExpiry(ctx);
        var moves = new List<SubtreeMove>();
        foreach (var outcome in tree)
        {
            var entry = outcome.After.Entry;
            var before = existing[entry.Id];
            var planned = outcome.Routes;
            var exclusions = exclusionsBy.GetValueOrDefault(entry.Id) ?? [];
            foreach (var key in before.Select(r => (r.SiteId, r.Locale)).Concat(planned.Select(r => (r.SiteId, r.Locale))).Distinct())
            {
                var oldRoutes = before.Where(r => r.SiteId == key.SiteId && r.Locale == key.Locale).ToList();
                var newRoutes = planned.Where(r => r.SiteId == key.SiteId && r.Locale == key.Locale).ToList();
                var oldPath = (oldRoutes.FirstOrDefault(r => r.Kind == RouteRow.Canonical) ?? oldRoutes.FirstOrDefault())?.Path;
                var newPath = (newRoutes.FirstOrDefault(r => r.Kind == RouteRow.Canonical) ?? newRoutes.FirstOrDefault())?.Path;
                if (oldPath is not null && newPath is not null && oldPath != newPath)
                {
                    moves.Add(new SubtreeMove(entry.Id, key.SiteId, key.Locale, oldPath, newPath) { Excluding = exclusions });
                }
            }
        }
        // All in one round trip, in this order.
        var moved = moves.Count == 0 ? [] : await ctx.Content.MoveDescendantRoutesAsync(moves, ct).ConfigureAwait(false);
        foreach (var (move, routes) in moves.Zip(moved))
        {
            var key = (move.SiteId, move.Locale);
            history.AddRange(routes.Select(r => new RouteHistoryRow(move.SiteId, move.Locale, r.OldPath, r.EntryId, r.Kind, ctx.Now, expiry, Replaces: true)));
            if (routes.Any(r => !r.Canonical))
            {
                if (!fallbacksBy.TryGetValue(move.EntryId, out var shown))
                {
                    fallbacksBy[move.EntryId] = shown = [];
                }
                shown.UnionWith(routes.Where(r => !r.Canonical).Select(r => r.EntryId));
            }
            var canonical = routes.Where(r => r.Canonical).Select(r => r.EntryId).ToList();
            if (canonical.Count > 0)
            {
                if (!movedBy.TryGetValue(move.EntryId, out var ids))
                {
                    movedBy[move.EntryId] = ids = [];
                }
                ids.UnionWith(canonical);
            }
            if (routes.Count > 0)
            {
                if (!movedIn.TryGetValue(key, out var all))
                {
                    movedIn[key] = all = [];
                }
                all.AddRange(routes.Select(r => r.EntryId));
            }
        }
        return (movedBy, fallbacksBy, movedIn, history);
    }

    /// <summary>
    /// What a publish's writes read about its entries (<see cref="PublishInputs"/>, read once before the first write),
    /// kept current as they write: revisions and version numbers count up, placements and the last child sort keys of
    /// parents follow what was placed.
    /// </summary>
    private sealed class PublishWrites(PublishInputs inputs, IEnumerable<Guid> placed, IReadOnlyDictionary<Guid, Guid?> treeParents)
    {
        public PublishInputs Inputs { get; } = inputs;

        private readonly Dictionary<Guid, string?> _futureTreePaths = [];

        /// <summary>
        /// The effective visibility of the publish's entries and their parents (read before the first write), kept current
        /// as entries are written (parents before children).
        /// </summary>
        public Dictionary<Guid, string> Effective { get; } = [];

        /// <summary>The publish's tree pages whose effective visibility changed: their placed subtrees are recomputed after the writes.</summary>
        public List<Guid> EffectiveChanged { get; } = [];

        /// <summary>The sort keys the publish gives its tree pages, among the siblings outside it (read with the inputs).</summary>
        public SiblingPlacer Placer { get; } = new(inputs.Siblings);

        private readonly Dictionary<Guid, long> _revisions = new(inputs.Revisions);
        private readonly Dictionary<(Guid, string), int> _numbers = new(inputs.LastNumbers);
        // Every entry whose placement was read: those without one have none.
        private readonly Dictionary<Guid, PlacementRow?> _placements = placed.Union(inputs.Placements.Keys).ToDictionary(id => id, id => inputs.Placements.GetValueOrDefault(id));

        // The entries in _placements below each page, by their tree paths; made when a page's path first changes.
        private Dictionary<Guid, HashSet<Guid>>? _below;

        /// <summary>The entry's next revision (counted up in storage too, without reading it back).</summary>
        public async ValueTask<long> NextRevisionAsync(OperationContext ctx, Guid entryId, CancellationToken ct)
        {
            if (!_revisions.TryGetValue(entryId, out var revision))
            {
                return _revisions[entryId] = await ctx.Content.NextRevisionAsync(entryId, ct).ConfigureAwait(false);
            }
            await ctx.Content.BumpRevisionAsync(entryId, ct).ConfigureAwait(false);
            return _revisions[entryId] = revision + 1;
        }

        /// <summary>The next version number of a part (its versions' and checkpoints' last, plus one).</summary>
        public int NextNumber(Guid entryId, string locale) => _numbers[(entryId, locale)] = _numbers.GetValueOrDefault((entryId, locale)) + 1;

        public async ValueTask<PlacementRow?> PlacementAsync(OperationContext ctx, Guid entryId, CancellationToken ct)
        {
            if (!_placements.TryGetValue(entryId, out var placement))
            {
                placement = await ctx.Content.GetPlacementAsync(entryId, ct).ConfigureAwait(false);
                Remember(entryId, placement);
            }
            return placement;
        }

        /// <summary>
        /// Where a page sits in the tree after this publish, before its own placement is written; null for a page without a
        /// place. By the parents the pages will have, never by a stored tree path: that may be from before a move of a page
        /// above it in this publish, or wrong since an earlier one (#926).
        /// </summary>
        public async ValueTask<string?> FutureTreePathAsync(OperationContext ctx, Guid entryId, CancellationToken ct)
        {
            var climbed = new List<Guid>();
            var seen = new HashSet<Guid>();
            string? path = null;
            for (Guid? next = entryId; next is { } id && !_futureTreePaths.TryGetValue(id, out path);)
            {
                if (!seen.Add(id))
                {
                    throw new InvalidOperationException($"The parents of entry '{id}' form a cycle while publishing.");
                }
                if (!treeParents.TryGetValue(id, out next))
                {
                    // Read with the publish's inputs, before its first write, for every page above one of its pages.
                    if (await PlacementAsync(ctx, id, ct).ConfigureAwait(false) is not { } placement)
                    {
                        _futureTreePaths[id] = null;
                        break;
                    }
                    next = placement.ParentId;
                }
                climbed.Add(id);
            }
            for (var i = climbed.Count - 1; i >= 0; i--)
            {
                path = path is null ? climbed[i].ToString() : path + "/" + climbed[i];
                _futureTreePaths[climbed[i]] = path;
            }
            return path;
        }

        public async ValueTask UpsertPlacementAsync(OperationContext ctx, PlacementRow placement, PlacementRow? stored, CancellationToken ct)
        {
            await ctx.Content.UpsertPlacementAsync(placement, stored, ct).ConfigureAwait(false);
            Remember(placement.EntryId, placement);
            if (stored is not null && stored.TreePath != placement.TreePath)
            {
                // The page's subtree moved with it (its stored tree paths were rewritten): the same for those read already.
                var from = stored.TreePath + "/";
                foreach (var id in Below().GetValueOrDefault(placement.EntryId)?.ToList() ?? [])
                {
                    if (_placements[id] is { } below && below.TreePath.StartsWith(from, StringComparison.Ordinal))
                    {
                        Remember(id, below with { TreePath = placement.TreePath + below.TreePath[stored.TreePath.Length..] });
                    }
                }
            }
        }

        public async ValueTask DeletePlacementAsync(OperationContext ctx, Guid entryId, CancellationToken ct)
        {
            await ctx.Content.DeletePlacementAsync(entryId, ct).ConfigureAwait(false);
            Remember(entryId, null);
        }

        private Dictionary<Guid, HashSet<Guid>> Below()
        {
            if (_below is null)
            {
                _below = [];
                foreach (var placement in _placements.Values.OfType<PlacementRow>())
                {
                    Index(placement);
                }
            }
            return _below;
        }

        private void Index(PlacementRow placement)
        {
            foreach (var above in placement.Ancestors)
            {
                if (!_below!.TryGetValue(above, out var below))
                {
                    _below[above] = below = [];
                }
                below.Add(placement.EntryId);
            }
        }

        private void Remember(Guid entryId, PlacementRow? placement)
        {
            if (_below is not null)
            {
                foreach (var above in _placements.GetValueOrDefault(entryId)?.Ancestors ?? [])
                {
                    _below.GetValueOrDefault(above)?.Remove(entryId);
                }
            }
            _placements[entryId] = placement;
            if (_below is not null && placement is not null)
            {
                Index(placement);
            }
        }
    }

    private static async ValueTask<EntryPublication> WriteEntryAsync(OperationContext ctx, EntryOutcome outcome, IReadOnlyList<RouteRow> existingRoutes, PublishParty party,
        PublishWrites writes, IReadOnlyDictionary<Guid, SortedSet<Guid>> movedDescendants, IReadOnlyDictionary<Guid, SortedSet<Guid>> movedFallbacks, ILookup<Guid, (Guid Entry, string? Site)> movedReferrers, CancellationToken ct)
    {
        var changesetId = party.ChangesetId;
        var plan = outcome.Plan;
        var before = outcome.Before;
        var after = outcome.After;
        var entry = after.Entry;
        var type = after.Type;
        var stubsBefore = writes.Inputs.Stubs[entry.Id].ToList();
        var drafts = writes.Inputs.Drafts[entry.Id].ToList();

        if (plan.Create)
        {
            await ctx.Content.SetCreatedInAsync(entry.Id, null, ct).ConfigureAwait(false);
        }
        if (plan.Lifecycle is { } lifecycle && lifecycle != before.Entry.Lifecycle)
        {
            await ctx.Content.SetLifecycleAsync(entry.Id, lifecycle, ct).ConfigureAwait(false);
            if (type.SingletonKey is { } keyField)
            {
                // A deleted keyed singleton frees its key for a new entry; a restore takes it back.
                await ctx.Content.SetSingletonKeyAsync(entry.Id, lifecycle == "deleted" ? null : KeyOf(after, keyField), ct).ConfigureAwait(false);
            }
        }

        long? revision = null;
        async ValueTask<long> Revision() => revision ??= await writes.NextRevisionAsync(ctx, entry.Id, ct).ConfigureAwait(false);

        var publishedParts = new List<PublishedPart>();
        var changes = new List<FieldChange>();
        foreach (var (beforePart, publishedPart) in outcome.Published)
        {
            var number = writes.NextNumber(entry.Id, publishedPart.Locale);
            var version = publishedPart.Published! with { Number = number };
            // The published draft's last checkpoint since its layer last published is the new version's other parent (and
            // versions.prune keeps it). Measured against the layer's own last publish, not the part's: a draft rebased onto
            // another layer's publish still names the checkpoint it saved before that.
            if (writes.Inputs.Checkpoints.GetValueOrDefault((entry.Id, publishedPart.Locale)) is { } checkpoint &&
                checkpoint.Number > writes.Inputs.LayerPublishNumbers.GetValueOrDefault((entry.Id, publishedPart.Locale)))
            {
                version = version with { ParentVersionIds = [.. version.ParentVersionIds, checkpoint.Id] };
            }
            // The version's values are in the part's shape already (Prepare made them so), and the old ones are copied only for a draft to rebase.
            // A copy is written and looked through (LoadedEntry.ToLookThrough): the version, and the changes told of below, last until the whole
            // publish is written, and SQLite looks inside what it writes.
            var newBase = (JsonObject)version.Data.DeepClone();
            await ctx.Content.InsertVersionAsync(version with { Data = newBase }, ct).ConfigureAwait(false);
            var publishedChanged = publishedPart.Schema.ChangedFrom(newBase, beforePart.BaseStored);
            JsonObject? oldBase = null;
            var row = publishedPart.Part;
            if (publishedChanged.Count > 0)
            {
                var rev = await Revision().ConfigureAwait(false);
                row = row with { PublishedRevision = rev, PublishedFieldRevisions = Bump(row.PublishedFieldRevisions, publishedChanged, rev) };
            }

            // The draft that was published goes away; every other draft of the part is rebased onto the new version.
            await ctx.Content.DeleteDraftAsync(entry.Id, publishedPart.Locale, changesetId, ct).ConfigureAwait(false);
            var hasShared = false;
            DraftRow? shared = null;
            foreach (var draft in drafts.Where(d => d.Locale == publishedPart.Locale && d.ChangesetId != changesetId))
            {
                hasShared |= draft.ChangesetId is null;
                (row, var rebased) = await RebaseAsync(ctx, publishedPart, row, draft, oldBase ??= beforePart.BaseFields, newBase, version.Id, Revision, ct).ConfigureAwait(false);
                shared = draft.ChangesetId is null ? rebased : shared;
            }
            if (changesetId is not null && !hasShared && publishedChanged.Count > 0)
            {
                // With no shared draft, the part's authoring view is the published version, which just changed.
                var rev = await Revision().ConfigureAwait(false);
                row = ViewRevisions.Bump(row, publishedChanged, rev, ctx.Now);
            }

            await ctx.Content.UpdatePartAsync(row, ct).ConfigureAwait(false);
            await ctx.Content.InsertVersionReferencesAsync(
                EntryWrites.VersionReferences(entry.Id, publishedPart.Locale, version.Id, outcome.VersionReferences(ctx.Schema, publishedPart.Schema, version)), ct).ConfigureAwait(false);
            await ctx.Content.SetPublishedReferencesAsync(entry.Id, publishedPart.Locale, version.Id, version.Id, beforePart.Base?.Id, ct).ConfigureAwait(false);
            // A matched list may still be carried into the shared draft: into the one the rebase left, with its conflict markers.
            after = after.WithPart(publishedPart with { Part = row, Published = version, SharedInChangeset = shared });

            var changed = publishedChanged;
            changes.AddRange(beforePart.Published is null
                ? FieldChanges.Between(beforePart.Schema, null, version.Data, changed)
                : FieldChanges.Between(beforePart.Schema, oldBase ?? beforePart.BaseOf(changed), newBase, changed));
            publishedParts.Add(new PublishedPart(publishedPart.IsInvariant ? null : publishedPart.Locale, version.Id, version.Number, changed));
        }

        foreach (var part in plan.Unpublish)
        {
            var row = await UnpublishPartAsync(ctx, before, part, drafts, party.Actor, ct).ConfigureAwait(false);
            after = after.WithPart(after.AllParts.First(p => p.Locale == part.Locale) with { Part = row, Published = null, LastPublished = part.Published });
        }
        foreach (var locale in plan.PublishUntilChanges.Keys)
        {
            if (plan.Publish.Any(p => p.Locale == locale) || plan.Unpublish.Any(p => p.Locale == locale))
            {
                continue; // written with the publish or cleared with the unpublish
            }
            var part = after.AllParts.First(p => p.Locale == locale);
            await ctx.Content.UpdatePartAsync(part.Part, ct).ConfigureAwait(false);
        }

        // Rule 13: the difference between the old and new published versions of the languages this publish wrote is
        // applied to the shared drafts of the languages it left out. The carry takes a revision of its own after the
        // publish's, since a publish's revision has no draftSaved event of its own.
        long? carryRevision = null;
        async ValueTask<long> CarryRevision()
        {
            if (carryRevision is not { } value)
            {
                carryRevision = value = await writes.NextRevisionAsync(ctx, entry.Id, ct).ConfigureAwait(false);
            }
            return value;
        }
        after = await MatchedWrites.CarryAfterPublishAsync(ctx, outcome, after, CarryRevision, after.CurrentParent, ct).ConfigureAwait(false);

        var live = entry.Lifecycle == "active" && entry.CreatedIn is null ? Publishing.LiveKeys(ctx.Schema, after) : [];
        var placementTags = new List<string>();
        if (type.IsTreePage && entry.SiteId is { } siteId)
        {
            var placedBefore = await writes.PlacementAsync(ctx, entry.Id, ct).ConfigureAwait(false);
            if (live.Count > 0)
            {
                after = after with { Placement = await PlaceAsync(ctx, after, siteId, writes, ct).ConfigureAwait(false) };
            }
            else
            {
                await writes.DeletePlacementAsync(ctx, entry.Id, ct).ConfigureAwait(false);
                after = after with { Placement = null };
            }
            if (placedBefore?.ParentId != after.Placement?.ParentId || placedBefore?.SortKey != after.Placement?.SortKey)
            {
                // Trees carry r:{site}:{locale}, and a move among siblings changes no path: its placement changing purges
                // them in every locale it is or was live in.
                placementTags.AddRange(live.Select(k => k.Locale).Concat(existingRoutes.Where(r => r.SiteId == siteId).Select(r => r.Locale))
                    .Distinct(StringComparer.Ordinal).Select(locale => $"r:{siteId}:{locale}"));
            }
            // A page coming live in a locale, or leaving it, changes that locale's tree (with its descendants) whether or
            // not a path changed with it.
            var wasLive = stubsBefore.Where(d => d.SiteId == siteId).Select(d => d.Locale).ToHashSet(StringComparer.Ordinal);
            var isLive = live.Where(k => k.SiteId == siteId).Select(k => k.Locale).ToHashSet(StringComparer.Ordinal);
            placementTags.AddRange(wasLive.Except(isLive).Concat(isLive.Except(wasLive)).Order(StringComparer.Ordinal).Select(locale => $"r:{siteId}:{locale}"));
            if (after.Placement is not null)
            {
                if (placedBefore is null)
                {
                    // Placed now: its drafted place is spent (publishing took its key as a recorded one).
                    await ctx.Content.DeleteDraftPlaceAsync(entry.Id, ct).ConfigureAwait(false);
                }
            }
            else if (placedBefore is not null || plan.Move is not null || before.Entry.CreatedIn is not null)
            {
                // Not placed: the drafted place keeps where the shared draft's tree shows the page, so publishing it again
                // puts it back there. The parent it moved to or was taken down (unpublished, deleted) under, and the key it
                // had there (or the one its move or create recorded); a row of its own, which no draft write touches.
                var draftKey = plan.Move is { SortKey.Length: > 0 } recorded ? recorded.SortKey : placedBefore?.SortKey ?? before.Created?.SortKey;
                await ctx.Content.SetDraftPlaceAsync(entry.Id, plan.Move?.ParentId ?? before.CurrentParent, draftKey, ct).ConfigureAwait(false);
            }
        }
        if (type.IsRedirect)
        {
            await ctx.Content.ReplaceSourceRoutesAsync(entry.Id, live.Count > 0 ? outcome.Redirects : [], ct).ConfigureAwait(false);
        }

        // Visibility (M20): the own one the plan sets, and the effective one the documents carry (written before they are
        // projected, which read it from the entry).
        var ownChanged = entry.Visibility != before.Entry.Visibility;
        if (ownChanged)
        {
            await ctx.Content.SetEntryVisibilityAsync(entry.Id, entry.Visibility, ct).ConfigureAwait(false);
        }
        var effectiveParent = type.IsTreePage && after.Placement?.ParentId is { } placedUnder ? writes.Effective.GetValueOrDefault(placedUnder) : null;
        // An entry that isn't live any more keeps the one it was last live with, its former parents' included: who could read it is asked
        // after it went (the change feed, webhooks).
        var effective = live.Count == 0 && before.WasEverLive ? before.Entry.EffectiveVisibility : Visibilities.Effective(type, entry.Visibility, effectiveParent).Encoded;
        var effectiveChanged = effective != before.Entry.EffectiveVisibility;
        if (effectiveChanged)
        {
            await ctx.Content.SetEffectiveVisibilityAsync([(entry.Id, effective)], ct).ConfigureAwait(false);
            if (type.IsTreePage && after.Placement is not null)
            {
                writes.EffectiveChanged.Add(entry.Id);
            }
        }
        writes.Effective[entry.Id] = effective;
        entry = entry with { EffectiveVisibility = effective };
        after = after with { Entry = entry };

        var routeChanges = type.IsPage
            ? await Routing.WriteRoutesAsync(ctx, after, live.Count > 0 || outcome.Routes.Count > 0 ? outcome.Routes : [], existingRoutes, ct, plan.EarlierPaths, plan.EarlierFallbackPaths).ConfigureAwait(false)
            : new Routing.RouteChanges([], type.IsRedirect ? RedirectCacheTags(ctx, outcome) : []);
        var sharedReferrer = false;
        var moved = movedDescendants.GetValueOrDefault(entry.Id) ?? [];
        var below = moved.Concat(movedFallbacks.GetValueOrDefault(entry.Id) ?? []).Distinct().ToList();
        if (below.Count > 0)
        {
            var linking = below.SelectMany(id => movedReferrers[id]).Distinct().ToList();
            sharedReferrer = linking.Any(r => r.Site is null);
            routeChanges = routeChanges with
            {
                Moved = [.. moved],
                CacheTags = [.. routeChanges.CacheTags, .. below.Concat(linking.Select(r => r.Entry).Order()).Distinct().Select(id => $"e:{id}")],
            };
        }
        // The routes just written are the planned ones (when the entry has documents).
        var stubsAfter = await Publishing.ProjectAsync(ctx, after, ct, type.IsPage ? outcome.CanonicalRoutes : [], outcome.Computed, outcome).ConfigureAwait(false);

        var cacheTags = new List<string> { $"e:{entry.Id}" };
        cacheTags.AddRange(routeChanges.CacheTags);
        cacheTags.AddRange(placementTags);
        foreach (var anchor in outcome.MovedAnchors)
        {
            // Every page below the anchor (and every response showing their URLs) carries the anchor's tag.
            cacheTags.Add($"a:{anchor.Id}");
            cacheTags.Add($"r:{anchor.SiteId}:{anchor.Locale}");
        }
        var referrers = writes.Inputs.Referrers[entry.Id].ToList();
        var stubTags = Publishing.StubTags(entry.Id, stubsBefore, stubsAfter, referrers);
        cacheTags.AddRange(stubTags);
        // Lists of the type where it is or was live: a list doesn't show (or carry e: for) an entry until it qualifies,
        // and its filter or sort may read any field, so every publish purges them, not only coming live or going.
        cacheTags.AddRange(Publishing.ListTags(ctx.Schema, entry.Type, stubsBefore.Concat(stubsAfter)));
        static bool Shared(IReadOnlyDictionary<Guid, string?> sites, Guid id) => sites.TryGetValue(id, out var site) && site is null;
        var sharedStubReferrer = stubTags.Count > 0 && referrers.Any(r => Shared(writes.Inputs.ReferrerSites, r.FromEntryId));
        var tags = Publishing.WithBudgetTag(ctx.Schema, cacheTags, entry.SiteId is null ? null : [entry.SiteId], allSites: entry.SiteId is null || sharedStubReferrer || sharedReferrer);
        var liveLocales = live.Select(k => k.Locale).ToList();
        var unpublished = plan.Unpublish.Select(p => p.IsInvariant ? null : p.Locale).ToList();
        var takedownUnpublished = plan.Takedown.Select(p => p.IsInvariant ? null : p.Locale).ToList();
        var otherUnpublished = plan.Unpublish.Where(p => !plan.Takedown.Any(t => t.Locale == p.Locale))
            .Select(p => p.IsInvariant ? null : p.Locale).ToList();

        if (plan.Lifecycle == "deleted" && before.Entry.Lifecycle != "deleted")
        {
            ctx.EmitAs(party.Actor, EventTypes.EntryDeleted, entry.Id, changesetId, new EntryLifecyclePayload(entry.Type, entry.SiteId), AroniaJson.Context.EntryLifecyclePayload, tags);
        }
        else
        {
            if (plan.Lifecycle == "active" && before.Entry.Lifecycle == "deleted")
            {
                ctx.EmitAs(party.Actor, EventTypes.EntryRestored, entry.Id, changesetId, new EntryLifecyclePayload(entry.Type, entry.SiteId), AroniaJson.Context.EntryLifecyclePayload,
                    type.IsRedirect ? tags : null);
            }
            if (takedownUnpublished.Count > 0)
            {
                // Aronia's own act, with no changeset of its own, even when a changeset republishes the entry at the same moment.
                ctx.EmitAs(Actor.System, EventTypes.EntryUnpublished, entry.Id, null, new EntryUnpublishedPayload(entry.Type, entry.SiteId, takedownUnpublished, liveLocales),
                    AroniaJson.Context.EntryUnpublishedPayload, tags);
            }
            if (otherUnpublished.Count > 0)
            {
                ctx.EmitAs(party.Actor, EventTypes.EntryUnpublished, entry.Id, changesetId, new EntryUnpublishedPayload(entry.Type, entry.SiteId, otherUnpublished, liveLocales),
                    AroniaJson.Context.EntryUnpublishedPayload, tags);
            }
            if (publishedParts.Count > 0)
            {
                ctx.EmitAs(party.Actor, EventTypes.EntryPublished, entry.Id, changesetId, new EntryPublishedPayload(
                    entry.Type, entry.SiteId, publishedParts, liveLocales,
                    [.. outcome.CanonicalRoutes.Select(r => new PublishedRoute(r.SiteId, r.Locale, r.Path))],
                    routeChanges.Moved), AroniaJson.Context.EntryPublishedPayload, tags);
            }
            else if (plan.Move is not null || (plan.Reroute && routeChanges.CacheTags.Count > 0))
            {
                ctx.EmitAs(party.Actor, EventTypes.EntryMoved, entry.Id, changesetId, new EntryMovedPayload(entry.Type, entry.SiteId, plan.Move?.ParentId ?? after.CurrentParent,
                    [.. outcome.CanonicalRoutes.Select(r => new PublishedRoute(r.SiteId, r.Locale, r.Path))], routeChanges.Moved),
                    AroniaJson.Context.EntryMovedPayload, tags);
            }
        }
        // An unpublish clears the end time without an entry.publishUntilChanged: entry.unpublished says so, and no
        // other event follows it (a changeset may record both an unpublish and a time change on the same part).
        var changedUntil = plan.PublishUntilChanges.Where(c => !plan.Unpublish.Any(p => p.Locale == c.Key)).ToList();
        if (changedUntil.Count > 0)
        {
            var changed = new List<PublishedPartUntil>();
            foreach (var (locale, _) in changedUntil)
            {
                var part = after.AllParts.First(p => p.Locale == locale);
                changed.Add(new PublishedPartUntil(part.IsInvariant ? null : part.Locale, part.Part.PublishUntil));
            }
            ctx.EmitAs(party.Actor, EventTypes.EntryPublishUntilChanged, entry.Id, changesetId,
                new EntryPublishUntilChangedPayload(entry.Type, entry.SiteId, changed), AroniaJson.Context.EntryPublishUntilChangedPayload, tags);
        }
        var publicationTags = tags;
        if ((ownChanged || effectiveChanged) && plan.Lifecycle != "deleted")
        {
            // Every routed page's routes listing and trees, and the responses of entries that reference it (they show its
            // stub, or null for it), whatever its stub says (M20's verification fixes).
            var visibilityReferrers = effectiveChanged ? referrers.Where(r => r.FromEntryId != entry.Id).Select(r => r.FromEntryId).Distinct().ToList() : [];
            var visibilityTags = Visibilities.Tags(ctx.Schema, entry.Id, entry.Type, entry.SiteId, type.IsPage,
                liveLocales.Concat(stubsBefore.Select(d => d.Locale)), effectiveChanged ? visibilityReferrers : null);
            visibilityTags = [.. Publishing.WithBudgetTag(ctx.Schema, visibilityTags, entry.SiteId is null ? null : [entry.SiteId],
                allSites: entry.SiteId is null || visibilityReferrers.Any(id => Shared(writes.Inputs.ReferrerSites, id)))];
            Visibilities.Emit(ctx, entry.Id, entry.Type, entry.SiteId, changesetId, entry.Visibility, effective,
                before.WasEverLive ? before.Entry.EffectiveVisibility : null, visibilityTags);
            // A changeset's publish carries them on its own event (its entries' events aren't revalidated one by one).
            publicationTags = [.. tags.Concat(visibilityTags).Distinct(StringComparer.Ordinal)];
        }
        return new EntryPublication(entry.Id, after, publishedParts, unpublished, changes, outcome.CanonicalRoutes, publicationTags)
        {
            Moved = routeChanges.Moved,
            History = routeChanges.History,
        };
    }

    /// <summary>The <c>r:{site}:{locale}</c> tags a manual redirect's changed answer carries: its locale before and after.</summary>
    private static IReadOnlyList<string> RedirectCacheTags(OperationContext ctx, EntryOutcome outcome)
    {
        var tags = new List<string>();
        void Add(string? siteId, ContentTypeSchema type, JsonObject? data)
        {
            foreach (var tag in Routing.RedirectCacheTags(ctx.Schema, siteId, type, data))
            {
                if (!tags.Contains(tag, StringComparer.Ordinal))
                {
                    tags.Add(tag);
                }
            }
        }
        Add(outcome.Before.Entry.SiteId, outcome.Before.Type, outcome.Before.Invariant.Published?.Data ?? outcome.Before.Invariant.LastPublished?.Data);
        Add(outcome.After.Entry.SiteId, outcome.After.Type, outcome.After.Invariant.Published?.Data);
        foreach (var route in outcome.Redirects)
        {
            var tag = $"r:{route.SiteId}:{route.Locale}";
            if (!tags.Contains(tag, StringComparer.Ordinal))
            {
                tags.Add(tag);
            }
        }
        return tags;
    }

    /// <summary>
    /// Rebases one draft of a published part onto the new version: fields the publish set to the draft's value leave
    /// the draft, fields it changed to something else get conflict markers, and fields whose view changed take a new
    /// revision (on the part for the shared draft, on the draft for a changeset's). Returns the part row, and the draft when it stays.
    /// </summary>
    private static async ValueTask<(PartRow Row, DraftRow? Draft)> RebaseAsync(OperationContext ctx, PartState part, PartRow row, DraftRow draft, JsonObject oldBase, JsonObject newBase,
        Guid versionId, Func<ValueTask<long>> revision, CancellationToken ct)
    {
        var schema = part.Schema;
        draft = EntryLoader.WithCurrentKeys(schema.Type, draft);
        var outcome = Conflicts.Rebase(schema, schema.Upgrade(draft.Data), draft.ChangedFields, draft.Bases, draft.Conflicts, oldBase, newBase, versionId, ctx.Now);
        if (outcome.Dropped.Count == 0 && outcome.Conflicted.Count == 0 && outcome.ViewChanged.Count == 0 && JsonNode.DeepEquals(outcome.Conflicts, draft.Conflicts))
        {
            // Nothing to rebase, but a shared draft that changes nothing goes as it does after a rebase (an unpublish left
            // one so publishing again brings the part back; once a changeset published it again, it is spent). Its view is
            // the new version's already (no field's view changed), so no revision moves. A changeset's empty draft stays:
            // it is the changeset's, as after a rebase.
            if (draft.ChangesetId is null && draft.ChangedFields.Count == 0)
            {
                await ctx.Content.DeleteDraftAsync(draft.EntryId, draft.Locale, null, ct).ConfigureAwait(false);
                return (row, null);
            }
            return (row, draft);
        }

        var rev = await revision().ConfigureAwait(false);
        var rebased = draft with
        {
            ChangedFields = outcome.ChangedFields,
            Bases = outcome.Bases,
            Conflicts = outcome.Conflicts,
        };
        if (draft.ChangesetId is null)
        {
            row = ViewRevisions.Bump(row, outcome.ViewChanged, rev, ctx.Now);
            rebased = rebased with { Revision = outcome.ViewChanged.Count > 0 ? rev : draft.Revision };
        }
        else if (outcome.ViewChanged.Count > 0)
        {
            rebased = rebased with { Revision = rev, FieldRevisions = Bump(draft.FieldRevisions ?? row.PublishedFieldRevisions, outcome.ViewChanged, rev) };
        }

        if (draft.ChangesetId is null && rebased.ChangedFields.Count == 0)
        {
            await ctx.Content.DeleteDraftAsync(draft.EntryId, draft.Locale, null, ct).ConfigureAwait(false);
        }
        else
        {
            await ctx.Content.SaveDraftAsync(rebased, ct).ConfigureAwait(false);
            if (draft.ChangesetId is { } changesetId)
            {
                // The changeset's content changed under it: an approval of what it was is dropped.
                ctx.RecordContentChange(changesetId);
            }
            if (outcome.Dropped.Count > 0)
            {
                await ctx.Content.ReplaceDraftReferencesAsync(draft.EntryId, draft.Locale, draft.ChangesetId,
                    EntryWrites.DraftReferences(ctx.Schema, schema, draft.EntryId, draft.Locale, draft.ChangesetId, draft.Data, rebased.ChangedFields), ct).ConfigureAwait(false);
            }
        }
        ctx.Emit(EventTypes.EntryDraftRebased, draft.EntryId, draft.ChangesetId,
            new DraftRebasedPayload(part.IsInvariant ? null : part.Locale, rebased.Revision, outcome.Dropped, outcome.Conflicted, outcome.ViewChanged),
            AroniaJson.Context.DraftRebasedPayload);
        return (row, draft.ChangesetId is null && rebased.ChangedFields.Count == 0 ? null : rebased);
    }

    /// <summary>
    /// Takes a part out of published state. Its content stays: its drafts stay based on the version it was published
    /// as, so their views, changed fields and bases don't change, and a part without a shared draft gets an empty one,
    /// so publishing again brings it back.
    /// </summary>
    private static async ValueTask<PartRow> UnpublishPartAsync(OperationContext ctx, LoadedEntry loaded, PartState part, IReadOnlyList<DraftRow> drafts, Actor actor, CancellationToken ct)
    {
        var entryId = loaded.Entry.Id;
        var row = part.Part with
        {
            PublishedVersionId = null, PublishedAt = null, UpdatedAt = ctx.Now,
            PublishUntil = null, PublishUntilFailure = null, PublishUntilRetryAt = null, PublishUntilAttempts = 0,
        };
        await ctx.Content.UpdatePartAsync(row, ct).ConfigureAwait(false);
        await ctx.Content.SetPublishedReferencesAsync(entryId, part.Locale, null, part.Published!.Id, part.Published.Id, ct).ConfigureAwait(false);
        if (!drafts.Any(d => d.Locale == part.Locale && d.ChangesetId is null))
        {
            await ctx.Content.SaveDraftAsync(new DraftRow(entryId, part.Locale, null, row.Revision, (JsonObject)part.Published!.Data.DeepClone(),
                part.IsInvariant ? loaded.CurrentParent : null, [], [], [], actor.ToRef(), ctx.Now), ct).ConfigureAwait(false);
        }
        return row;
    }

    /// <summary>A deleted keyed singleton gave up its key; restoring it takes the key back, unless another entry has it now.</summary>
    public static async ValueTask CheckRestoredKeyAsync(OperationContext ctx, LoadedEntry entry, CancellationToken ct)
    {
        if (entry.Type.SingletonKey is not { } keyField || entry.Entry.SiteId is not { } site)
        {
            return;
        }
        var key = KeyOf(entry, keyField);
        if (await ctx.Content.FindSingletonAsync(entry.Entry.Type, site, key, ct).ConfigureAwait(false) is { } holder && holder != entry.Entry.Id)
        {
            throw Fail.Conflict(ConflictReason.SingletonExists, $"The site '{site}' has another {entry.Entry.Type} '{key}' ('{holder}') since this one was deleted.",
                "Delete that one first, or keep this one deleted.");
        }
    }

    /// <summary>Gives a restored keyed singleton its key back (after <see cref="CheckRestoredKeyAsync"/>).</summary>
    public static async ValueTask RestoreKeyAsync(OperationContext ctx, LoadedEntry entry, CancellationToken ct)
    {
        if (entry.Type.SingletonKey is { } keyField)
        {
            await ctx.Content.SetSingletonKeyAsync(entry.Entry.Id, KeyOf(entry, keyField), ct).ConfigureAwait(false);
        }
    }

    /// <summary>A keyed singleton's key: its key field's value (invariant, fixed once created).</summary>
    private static string KeyOf(LoadedEntry entry, string keyField) =>
        entry.Invariant.CurrentFields[keyField] is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.String ? value.GetValue<string>().Trim() : "";

    private static JsonObject Bump(JsonObject revisions, IEnumerable<string> fields, long revision)
    {
        var result = (JsonObject)revisions.DeepClone();
        foreach (var field in fields)
        {
            result[field] = revision;
        }
        return result;
    }

    /// <summary>
    /// Writes a live tree page's placement: where it moved to, or, the first time, where the changeset that created it put
    /// it (after or before a sibling), else at the end of its parent's children (<see cref="AppendOrder"/>); a recorded
    /// key a sibling holds by now moves right after it (<see cref="SiblingPlacer"/>). Its materialised path is its
    /// parent's path and its id (its subtree's paths follow it).
    /// </summary>
    private static async ValueTask<PlacementRow> PlaceAsync(OperationContext ctx, LoadedEntry loaded, string siteId, PublishWrites writes, CancellationToken ct)
    {
        var parentId = loaded.CurrentParent;
        var stored = await writes.PlacementAsync(ctx, loaded.Entry.Id, ct).ConfigureAwait(false);
        var parentPath = parentId is { } pid ? await writes.FutureTreePathAsync(ctx, pid, ct).ConfigureAwait(false) : null;
        var treePath = parentPath is null ? loaded.Entry.Id.ToString() : parentPath + "/" + loaded.Entry.Id;
        var sortKey = writes.Placer.Resolve(siteId, parentId, Request(loaded, stored));
        if (stored is not null && stored.ParentId == parentId && stored.TreePath == treePath && sortKey == stored.SortKey)
        {
            return stored;
        }
        var placement = new PlacementRow(loaded.Entry.Id, parentId, sortKey, siteId) { TreePath = treePath };
        await writes.UpsertPlacementAsync(ctx, placement, stored, ct).ConfigureAwait(false);
        return placement;
    }

    /// <summary>What publishing does with a live tree page's place (<see cref="PlacementRequest.For"/>), given its stored placement.</summary>
    private static PlacementRequest Request(LoadedEntry loaded, PlacementRow? stored) =>
        PlacementRequest.For(loaded.Entry.Id, loaded.CurrentParent,
            loaded.Placement is { } desired && desired != stored ? (desired.ParentId, desired.SortKey) : null,
            stored is null ? null : (stored.ParentId, stored.SortKey),
            loaded.Created is { } created ? (created.Parent, created.SortKey, created.Order) : null);

    /// <summary>Whether the publish leaves the page live (in some locale), so it is placed (<see cref="WriteEntryAsync"/>).</summary>
    private static bool Placed(OperationContext ctx, LoadedEntry after) =>
        after.Entry.Lifecycle == "active" && after.Entry.CreatedIn is null && Publishing.LiveKeys(ctx.Schema, after).Count > 0;

    /// <summary>
    /// What placing the publish's tree pages reads about their siblings outside it: the last key under each parent, and
    /// the keys from each key a changeset recorded (read with the publish's inputs, so nothing is read per page).
    /// </summary>
    private static List<SiblingProbe> SiblingProbes(IEnumerable<EntryOutcome> tree)
    {
        var probes = new HashSet<SiblingProbe>();
        foreach (var outcome in tree)
        {
            var (site, parent) = (outcome.After.Entry.SiteId!, outcome.After.CurrentParent);
            probes.Add(new SiblingProbe(site, parent, null));
            if (outcome.After.Placement is { SortKey.Length: > 0 } placement && placement.ParentId == parent)
            {
                probes.Add(new SiblingProbe(site, parent, placement.SortKey));
            }
            if (outcome.After.Created is { SortKey: { Length: > 0 } key } created && created.Parent == parent)
            {
                probes.Add(new SiblingProbe(site, parent, key));
            }
        }
        return [.. probes];
    }
}
