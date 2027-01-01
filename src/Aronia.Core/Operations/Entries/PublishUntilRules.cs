using Aronia.Content;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// Publish until: effective end times and the rules a publish checks with them
/// (docs/spec/03-content-model.md#publish-until). A time is refused when the unpublish it names would be refused
/// (rule 7), and a publish is refused when it would leave something live beyond what it needs (rule 8).
/// </summary>
internal static class PublishUntilRules
{
    public static DateTimeOffset? Effective(LoadedEntry entry, string? locale)
    {
        var (invariant, variant) = OwnTimes(entry, locale);
        return invariant is { } a && variant is { } b ? (a < b ? a : b) : invariant ?? variant;
    }

    /// <summary>The entry's own time (its invariant part's) and the locale variant's own time in this layer.</summary>
    public static (DateTimeOffset? Entry, DateTimeOffset? Locale) OwnTimes(LoadedEntry entry, string? locale)
    {
        if (!entry.Type.HasVariants || locale is null)
        {
            return (entry.Invariant.PublishUntil, null);
        }
        return (entry.Invariant.PublishUntil, entry.Variant(locale)?.PublishUntil);
    }

    /// <summary>Whether <paramref name="a"/> ends before <paramref name="b"/>; null is no end (it never ends).</summary>
    private static bool Earlier(DateTimeOffset? a, DateTimeOffset? b) =>
        a is { } first && (b is not { } second || first < second);

    /// <summary>The entry as it is at <paramref name="at"/>: parts whose end time has passed are taken down, with their times cleared.</summary>
    public static LoadedEntry Ended(LoadedEntry loaded, DateTimeOffset at)
    {
        if (loaded.Entry.Lifecycle != "active" || loaded.Entry.CreatedIn is not null)
        {
            return loaded;
        }
        var whole = loaded.Invariant.Published is not null && loaded.Invariant.PublishUntil is { } until && until <= at;
        PartState End(PartState part)
        {
            if (part.Published is null || !(whole || (!part.IsInvariant && part.PublishUntil is { } own && own <= at)))
            {
                return part;
            }
            return part with
            {
                Part = part.Part with
                {
                    PublishedVersionId = null, PublishedAt = null, PublishUntil = null,
                    PublishUntilFailure = null, PublishUntilRetryAt = null, PublishUntilAttempts = 0,
                },
                Published = null,
                LastPublished = part.Published,
                PublishUntilChanged = false,
                PublishUntilChange = null,
            };
        }

        var invariant = End(loaded.Invariant);
        var variants = loaded.Variants.ToDictionary(v => v.Key, v => End(v.Value), StringComparer.Ordinal);
        return invariant == loaded.Invariant && variants.All(v => ReferenceEquals(v.Value, loaded.Variants[v.Key]))
            ? loaded
            : loaded with { Invariant = invariant, Variants = variants };
    }

    /// <summary>
    /// Reads in batches what rule 8 checks for every entry a publish holds: the end times of what they require and of
    /// their ancestors, and, only for entries that end, their referrers and descendants, with their times and live
    /// documents. An entry without an end time reads no referrers or descendants here.
    /// </summary>
    public static async ValueTask PrefetchAsync(OperationContext ctx, FutureState state, IReadOnlyList<EntryOutcome> outcomes, CancellationToken ct)
    {
        var targets = new HashSet<Guid>();
        var ancestors = new HashSet<Guid>();
        var finiteEntries = new HashSet<Guid>();
        var finiteSubtrees = new HashSet<Guid>();
        var routedKeys = new List<(Guid Entry, string SiteId, string Locale)>();
        foreach (var outcome in outcomes)
        {
            if (outcome.Plan.PublishUntilChanges.Values.Any(v => v is not null) && outcome.After.Type.IsPage && outcome.After.Entry.SiteId is { } pageSite)
            {
                // Rule 7 asks at the end time whether live children remain; read the pages' routed children together.
                foreach (var key in Publishing.LiveKeys(ctx.Schema, outcome.After))
                {
                    routedKeys.Add((outcome.After.Entry.Id, pageSite, key.Locale));
                }
            }
        }
        if (routedKeys.Count > 0)
        {
            await state.PrefetchRoutedChildrenAsync(routedKeys, ct).ConfigureAwait(false);
        }
        foreach (var outcome in outcomes)
        {
            var after = outcome.After;
            if (after.Entry.Lifecycle != "active" || after.Entry.CreatedIn is not null || after.AllParts.All(p => p.Published is null))
            {
                continue;
            }
            var live = state.LiveKeys(after);
            if (live.Count == 0)
            {
                continue;
            }
            targets.UnionWith((outcome.References ?? Publishing.References(ctx, after, live)).Required.Select(r => r.Ref.Target).Where(id => id != after.Entry.Id));
            if (live.Any(k => Effective(after, k.Locale) is not null))
            {
                finiteEntries.Add(after.Entry.Id);
                if (after.Type.IsTreePage)
                {
                    finiteSubtrees.Add(after.Entry.Id);
                }
            }
            if (after.Type.IsTreePage)
            {
                ancestors.UnionWith(await state.AncestorsAsync(after.Entry.Id, ct).ConfigureAwait(false));
            }
        }
        if (targets.Count > 0)
        {
            // The documents read for required references carry the end times too.
            await state.LiveDocumentsAsync(targets, ct).ConfigureAwait(false);
        }
        if (ancestors.Count > 0)
        {
            // The placement read is made anyway (depth and path), and carries the ancestors' end times.
            await state.PrefetchPlacementsAsync(ancestors, ct).ConfigureAwait(false);
        }
        if (finiteEntries.Count > 0)
        {
            await state.PrefetchReferrersAsync(finiteEntries, ct).ConfigureAwait(false);
            var referrers = await state.RequiredReferrersAsync(finiteEntries, ct).ConfigureAwait(false);
            var referrerIds = referrers.Select(r => r.FromEntryId).ToHashSet();
            if (referrerIds.Count > 0)
            {
                await state.LiveDocumentsAsync(referrerIds, ct).ConfigureAwait(false);
                await state.PrefetchPublishUntilAsync(referrerIds, ct).ConfigureAwait(false);
            }
        }
        if (finiteSubtrees.Count > 0)
        {
            await state.SubtreesAsync(finiteSubtrees, ct).ConfigureAwait(false);
            var descendants = new HashSet<Guid>();
            foreach (var id in finiteSubtrees)
            {
                descendants.UnionWith(await state.DescendantsAsync(id, ct).ConfigureAwait(false));
            }
            if (descendants.Count > 0)
            {
                await state.LiveDocumentsAsync(descendants, ct).ConfigureAwait(false);
                await state.PrefetchPublishUntilAsync(descendants, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Refuses content whose effective end time has already passed at <paramref name="publishMoment"/>: it can't go
    /// live again, because the worker would take it down at its next run. Checked before the refusals of the unpublish
    /// it would cause (referrers, children, a mount), since the time in the publish can't succeed whatever they do. A
    /// scheduled changeset is judged at its own publishAt, so one that runs late after downtime still publishes; sync
    /// carries its own times.
    /// </summary>
    public static void ValidatePassed(OperationContext ctx, FutureState state, EntryOutcome outcome, DateTimeOffset? publishMoment)
    {
        var after = outcome.After;
        var entry = after.Entry;
        if (entry.Lifecycle != "active" || entry.CreatedIn is not null || after.AllParts.All(p => p.Published is null))
        {
            return;
        }
        if (!ctx.AllowsPastPublishUntil && publishMoment is { } dueAt)
        {
            foreach (var key in state.LiveKeys(after))
            {
                // A carried-only language that has ended is left out of this publish, not published with a past time.
                if (outcome.Plan.SkippedCarried.Any(p => p.Locale == key.Locale))
                {
                    continue;
                }
                if (Effective(after, key.Locale) is { } end && end <= dueAt)
                {
                    throw Passed(entry, key.Locale, end, dueAt);
                }
            }
        }
    }

    public static async ValueTask ValidateAsync(OperationContext ctx, FutureState state, EntryOutcome outcome,
        IReadOnlyList<(DocumentKey Key, ReferenceOccurrence Ref)> required, CancellationToken ct)
    {
        var after = outcome.After;
        var entry = after.Entry;
        var timeChanges = outcome.Plan.PublishUntilChanges;
        if (timeChanges.Count > 0)
        {
            await CheckSetAsync(ctx, state, outcome, required, timeChanges, ct).ConfigureAwait(false);
        }
        if (entry.Lifecycle != "active" || entry.CreatedIn is not null || after.AllParts.All(p => p.Published is null))
        {
            return;
        }
        // Rule 8 guards publishing and setting an end time, and an unpublish that leaves the entry live in another
        // language: the language that stays can be reached through fallback by a referrer that outlives its end. A due
        // takedown has its own selection, which keeps what live content still needs language by language.
        if (outcome.Plan.Publish.Count > 0 || outcome.Plan.PublishUntilChanges.Count > 0 || outcome.Plan.Move is not null
            || (outcome.Plan.Unpublish.Count > 0 && outcome.Plan.Takedown.Count == 0 && state.LiveKeys(after).Count > 0))
        {
            await CheckLaterPublishAsync(ctx, state, outcome, required, ct).ConfigureAwait(false);
        }
    }

    private static ProblemException Passed(EntryRow entry, string? locale, DateTimeOffset end, DateTimeOffset at) =>
        Fail.Validation(ValidationReason.PublishUntilPassed, "The entry's end time has already passed",
            $"The entry '{entry.Id}'{(locale is null ? "" : $" ({locale})")} ends at {end.UtcDateTime:O}, which is not after the publish time {at.UtcDateTime:O}, so it wouldn't stay published.",
            "Publish with a later publishUntil, or cancel the end time first with entries.setPublishUntil.",
            [new ProblemError("/sys/publishUntil", "publishUntilPassed", $"The end time {end.UtcDateTime:O} has already passed") { Entry = entry.Id, Locale = locale }]);

    /// <summary>Rule 7: a time is refused when the unpublish it names would be refused then. Content that ends no later doesn't count.</summary>
    private static async ValueTask CheckSetAsync(OperationContext ctx, FutureState state, EntryOutcome outcome, IReadOnlyList<(DocumentKey Key, ReferenceOccurrence Ref)> required,
        IReadOnlyDictionary<string, DateTimeOffset?> changes, CancellationToken ct)
    {
        var after = outcome.After;
        var entry = after.Entry;
        var sites = entry.SiteId is { } s ? [s] : (IReadOnlyList<string>)ctx.Schema.Sites.Select(x => x.Id).ToList();
        var live = Publishing.LiveKeys(ctx.Schema, after);
        foreach (var (locale, until) in changes)
        {
            if (until is not { } at)
            {
                continue;
            }
            var invariant = locale == PartRow.Invariant;
            // A time on a part that isn't live is kept for its next publish (Plan): it takes nothing down at its
            // time, so there is no unpublish for rule 7 to refuse.
            if (invariant ? live.Count == 0 : !live.Any(k => k.Locale == locale))
            {
                continue;
            }
            // Ask the takedown's own checks at the time: the state's horizon ends content that ends no later, so only
            // what would still be live then counts, in the fallback chain each reader actually looks through.
            var atState = state.Clone();
            atState.At = at;
            await Publishing.CheckReferrersAsync(ctx, atState, after, ct).ConfigureAwait(false);
            if (after.Type.IsPage)
            {
                await Publishing.CheckChildrenAsync(ctx, atState, after, after, ct).ConfigureAwait(false);
            }
            // Something is mounted on it: pages that are live under the mount in this state and time.
            var mounts = ctx.Schema.Types.Where(t => t.Route?.Mount is { SettingsType: not null, Field: not null })
                .Select(t => t.Route!.Mount!).DistinctBy(m => (m.SettingsType!, m.Field!)).ToList();
            foreach (var siteId in sites)
            {
                if (ctx.Schema.FindSite(siteId) is not { } site)
                {
                    continue;
                }
                foreach (var mount in mounts)
                {
                    if (after.Type.IsTreePage)
                    {
                        foreach (var anchorLocale in site.Locales.Where(l => invariant || l == locale))
                        {
                            if (await state.MountTargetPageAsync(site.Id, anchorLocale, mount.SettingsType!, mount.Field!, ct).ConfigureAwait(false) != entry.Id)
                            {
                                continue;
                            }
                            var mounted = await atState.MountedPagesAsync(site.Id, anchorLocale, mount.SettingsType!, mount.Field!, ct).ConfigureAwait(false);
                            if (mounted.Count > 0)
                            {
                                throw MountInUse(ctx, site.Id, anchorLocale, mount.SettingsType!, mount.Field!, at, mounted);
                            }
                        }
                    }
                    if (mount.SettingsType == after.Type.Key)
                    {
                        foreach (var anchorLocale in site.Locales.Where(l => invariant || l == locale))
                        {
                            var mounted = await atState.MountedPagesAsync(site.Id, anchorLocale, mount.SettingsType!, mount.Field!, ct).ConfigureAwait(false);
                            if (mounted.Count > 0)
                            {
                                throw MountInUse(ctx, site.Id, anchorLocale, mount.SettingsType!, mount.Field!, at, mounted);
                            }
                        }
                    }
                }
            }
        }
    }

    private static ProblemException MountInUse(OperationContext ctx, string site, string locale, string settingsType, string field,
        DateTimeOffset at, IReadOnlyList<Guid> mounted)
    {
        var key = RouteSchema.MountKey(settingsType, field);
        return Fail.Validation(ValidationReason.MountInUse, "The mount would disappear while pages below it are live at its end time",
            $"Published pages are mounted under '{key}' in '{site}' ({locale}) at {at.UtcDateTime:O}: {string.Join(", ", mounted.Select(page => $"'{page}'"))}.",
            "Give those pages an end time no later than this one, or point the mount elsewhere first.",
            [.. mounted.Select((page, i) => new ProblemError($"/mounted/{i}", "mountInUse", $"Entry '{page}' is mounted there") { Entry = page, Locale = locale })]);
    }

    /// <summary>Rule 8: a later publish may not make an end time impossible. Only the times of related entries are read.</summary>
    private static async ValueTask CheckLaterPublishAsync(OperationContext ctx, FutureState state, EntryOutcome outcome,
        IReadOnlyList<(DocumentKey Key, ReferenceOccurrence Ref)> required, CancellationToken ct)
    {
        var after = outcome.After;
        var entry = after.Entry;
        var live = state.LiveKeys(after);
        var targetIds = required.Select(r => r.Ref.Target).Where(id => id != entry.Id).Distinct().ToList();
        var entryEnds = live.Any(k => Effective(after, k.Locale) is not null);
        var referrers = entryEnds && entry.Id != Guid.Empty ? await state.RequiredReferrersAsync([entry.Id], ct).ConfigureAwait(false) : [];
        var referrerIds = referrers.Select(r => r.FromEntryId).Where(id => id != entry.Id).Distinct().ToList();
        var ancestors = after.Type.IsTreePage ? await state.AncestorsAsync(entry.Id, ct).ConfigureAwait(false) : [];
        IReadOnlyList<Guid> descendants = entryEnds && after.Type.IsTreePage
            ? await state.DescendantsAsync(entry.Id, ct).ConfigureAwait(false)
            : [];
        var docs = await state.LiveDocumentsAsync(targetIds.Concat(referrerIds).Concat(descendants).Append(entry.Id).Distinct().ToList(), ct).ConfigureAwait(false);
        await state.PrefetchPublishUntilAsync(targetIds.Concat(referrerIds).Concat(ancestors).Concat(descendants), ct).ConfigureAwait(false);

        // A required reference to an entry that ends sooner.
        foreach (var (key, reference) in required)
        {
            if (reference.Target == entry.Id)
            {
                continue;
            }
            var referrerEnd = Effective(after, key.Locale);
            var target = await AvailabilityAsync(ctx, state, docs, reference.Target, key.SiteId, key.Locale, ct).ConfigureAwait(false);
            if (target.Any && Earlier(target.End, referrerEnd))
            {
                throw Conflict(ctx, entry, reference.Target,
                    referrerEnd is null
                        ? $"'{reference.Path}' of '{entry.Id}' would require '{reference.Target}', which ends at {target.End?.UtcDateTime:O}, but '{entry.Id}' has no end time."
                        : $"'{reference.Path}' of '{entry.Id}' would require '{reference.Target}', which ends at {target.End?.UtcDateTime:O}, before '{entry.Id}' ends at {referrerEnd?.UtcDateTime:O}.",
                    [new ProblemError(reference.Pointer, "publishUntilConflict", $"The required reference points to an entry that ends sooner") { Entry = entry.Id, Target = reference.Target }]);
            }
        }
        // A published reference that outlives the end of what it requires.
        if (entryEnds)
        foreach (var row in referrers)
        {
            if (row.FromEntryId == entry.Id)
            {
                continue;
            }
            foreach (var doc in docs.GetValueOrDefault(row.FromEntryId) ?? [])
            {
                if (row.FromLocale.Length > 0 && row.FromLocale != doc.Locale)
                {
                    continue;
                }
                var referrerEnd = await state.EffectivePublishUntilAsync(row.FromEntryId, doc.Locale, ct).ConfigureAwait(false);
                var target = await AvailabilityAsync(ctx, state, docs, entry.Id, doc.SiteId, doc.Locale, ct).ConfigureAwait(false);
                if (target.Any && Earlier(target.End, referrerEnd))
                {
                    throw Conflict(ctx, entry, row.FromEntryId,
                        referrerEnd is null
                            ? $"'{row.FieldPath}' of '{row.FromEntryId}' ({doc.Locale}) would require '{entry.Id}', which ends at {target.End?.UtcDateTime:O}, but '{row.FromEntryId}' has no end time."
                            : $"'{row.FieldPath}' of '{row.FromEntryId}' ({doc.Locale}) would require '{entry.Id}', which ends at {target.End?.UtcDateTime:O}, before '{row.FromEntryId}' ends at {referrerEnd?.UtcDateTime:O}.",
                        [new ProblemError($"/referrers/0", "publishUntilConflict", $"'{row.FieldPath}' of '{row.FromEntryId}' requires an entry that ends sooner")
                        {
                            Entry = row.FromEntryId, Locale = doc.Locale, Target = entry.Id,
                        }]);
                }
            }
        }

        if (after.Type.IsTreePage)
        {
            // Above it: a page can't outlive its parent.
            foreach (var ancestor in ancestors)
            {
                foreach (var key in live)
                {
                    var pageEnd = Effective(after, key.Locale);
                    var ancestorEnd = await state.EffectivePublishUntilAsync(ancestor, key.Locale, ct).ConfigureAwait(false);
                    if (Earlier(ancestorEnd, pageEnd))
                    {
                        throw Conflict(ctx, entry, ancestor,
                            pageEnd is null
                                ? $"The page '{entry.Id}' has no end time, but its parent '{ancestor}' ends at {ancestorEnd?.UtcDateTime:O}."
                                : $"The page '{entry.Id}' would stay live until {pageEnd?.UtcDateTime:O}, after its parent '{ancestor}' ends at {ancestorEnd?.UtcDateTime:O}.",
                            [new ProblemError("/entry", "publishUntilConflict", $"The parent '{ancestor}' ends sooner") { Entry = entry.Id, Locale = key.Locale, Target = ancestor }]);
                    }
                }
            }
            // Below it: a page can't end before a live child that needs its path.
            foreach (var descendant in descendants)
            {
                foreach (var doc in docs.GetValueOrDefault(descendant) ?? [])
                {
                    if (entry.SiteId is { } site && doc.SiteId is { } childSite && childSite != site)
                    {
                        continue;
                    }
                    var descendantEnd = await state.EffectivePublishUntilAsync(descendant, doc.Locale, ct).ConfigureAwait(false);
                    var pageEnd = Effective(after, doc.Locale);
                    if (Earlier(pageEnd, descendantEnd))
                    {
                        throw Conflict(ctx, entry, descendant,
                            descendantEnd is null
                                ? $"The page '{entry.Id}' would end at {pageEnd?.UtcDateTime:O}, before the live child '{descendant}', which has no end time ({doc.Locale})."
                                : $"The page '{entry.Id}' would end at {pageEnd?.UtcDateTime:O}, before the live child '{descendant}' ends at {descendantEnd?.UtcDateTime:O} ({doc.Locale}).",
                            [new ProblemError("/children/0", "publishUntilConflict", $"'{descendant}' is a live child in '{doc.Locale}' that ends later")
                            {
                                Entry = descendant, Locale = doc.Locale,
                            }]);
                    }
                }
            }
        }

        // Mounts: a mounted page can't outlive its mount target or settings, and pages mounted below a settings
        // singleton or its mount page can't outlive either.
        if (after.Entry.SiteId is { } siteId)
        {
            foreach (var key in live)
            {
                if (ctx.Schema.FindSite(siteId) is not { } site)
                {
                    break;
                }
                var pageEnd = Effective(after, key.Locale);
                // The outcome is a mounted page: its mount target is the page the settings point to, and the settings
                // singleton that makes the mount must live for the page too.
                if (after.Type.Route?.Mount is { } mount)
                {
                    var settingsId = await state.SingletonAsync(mount.SettingsType!, site.Id, ct).ConfigureAwait(false);
                    var targetPage = await state.MountTargetPageAsync(site.Id, key.Locale, mount.SettingsType!, mount.Field!, ct).ConfigureAwait(false);
                    if (targetPage is { } mountPage)
                    {
                        // The route read is made anyway for the mount's path; it carries the mount page's end time.
                        await state.StoredCanonicalRouteAsync(site.Id, key.Locale, mountPage, ct).ConfigureAwait(false);
                        var targetEnd = await state.EffectivePublishUntilAsync(mountPage, key.Locale, ct).ConfigureAwait(false);
                        if (Earlier(targetEnd, pageEnd))
                        {
                            throw Conflict(ctx, entry, mountPage,
                                pageEnd is null
                                    ? $"The mounted page '{entry.Id}' has no end time, but its mount page '{mountPage}' ends at {targetEnd?.UtcDateTime:O}."
                                    : $"The mounted page '{entry.Id}' would stay live until {pageEnd?.UtcDateTime:O}, after its mount page '{mountPage}' ends at {targetEnd?.UtcDateTime:O}.",
                                [new ProblemError("/entry", "publishUntilConflict", $"The mount page '{mountPage}' ends sooner") { Entry = entry.Id, Locale = key.Locale, Target = mountPage }]);
                        }
                    }
                    if (settingsId is { } settings)
                    {
                        var mountSettingsEnd = await state.EffectivePublishUntilAsync(settings, key.Locale, ct).ConfigureAwait(false);
                        if (Earlier(mountSettingsEnd, pageEnd))
                        {
                            throw Conflict(ctx, entry, settings,
                                pageEnd is null
                                    ? $"The mounted page '{entry.Id}' has no end time, but the settings '{settings}' that make its mount end at {mountSettingsEnd?.UtcDateTime:O}."
                                    : $"The mounted page '{entry.Id}' would stay live until {pageEnd?.UtcDateTime:O}, after the settings '{settings}' that make its mount end at {mountSettingsEnd?.UtcDateTime:O}.",
                                [new ProblemError("/entry", "publishUntilConflict", $"The mount settings '{settings}' end sooner") { Entry = entry.Id, Locale = key.Locale, Target = settings }]);
                        }
                    }
                }
                // The outcome is a mount settings singleton: pages mounted below its target can't outlive the target or
                // the settings singleton that makes the mount.
                var settingsEnd = Effective(after, key.Locale);
                foreach (var mountedType in ctx.Schema.Types.Where(t => t.Route?.Mount is not null && t.Route.AnchorKey is not null && t.Route.Mount.SettingsType == after.Type.Key))
                {
                    var mountPattern = mountedType.Route!.Mount!;
                    var targetPage = await state.MountTargetPageAsync(site.Id, key.Locale, mountPattern.SettingsType!, mountPattern.Field!, ct).ConfigureAwait(false);
                    if (targetPage is { } target)
                    {
                        await state.StoredCanonicalRouteAsync(site.Id, key.Locale, target, ct).ConfigureAwait(false);
                    }
                    var targetEnd = targetPage is { } t ? await state.EffectivePublishUntilAsync(t, key.Locale, ct).ConfigureAwait(false) : (DateTimeOffset?)null;
                    // Nothing ends here, so every mounted page is within it: no reads of the pages below.
                    if (settingsEnd is null && targetEnd is null)
                    {
                        continue;
                    }
                    var mounted = await state.MountedPagesAsync(site.Id, key.Locale, mountPattern.SettingsType!, mountPattern.Field!, ct).ConfigureAwait(false);
                    if (mounted.Count == 0)
                    {
                        continue;
                    }
                    // The mounted pages' times in one statement, not one per page.
                    await state.PrefetchPublishUntilAsync(mounted, ct).ConfigureAwait(false);
                    var mountKey = RouteSchema.MountKey(mountPattern.SettingsType!, mountPattern.Field!);
                    foreach (var page in mounted)
                    {
                        var mountedEnd = await state.EffectivePublishUntilAsync(page, key.Locale, ct).ConfigureAwait(false);
                        if (Earlier(settingsEnd, mountedEnd))
                        {
                            throw Conflict(ctx, entry, page,
                                Earlier(settingsEnd, mountedEnd) && mountedEnd is null
                                    ? $"Pages mounted under '{mountKey}' ({key.Locale}) have no end time, after the settings '{entry.Id}' ends at {settingsEnd!.Value.UtcDateTime:O}."
                                    : $"Pages mounted under '{mountKey}' ({key.Locale}) would stay live until {mountedEnd?.UtcDateTime:O}, after the settings '{entry.Id}' ends at {settingsEnd?.UtcDateTime:O}.",
                                [new ProblemError("/mounted/0", "publishUntilConflict", $"'{page}' is mounted there and outlives the settings") { Entry = page, Locale = key.Locale }]);
                        }
                        if (Earlier(targetEnd, mountedEnd))
                        {
                            throw Conflict(ctx, entry, page,
                                mountedEnd is null
                                    ? $"Pages mounted under '{mountKey}' ({key.Locale}) have no end time, after the mount page ends at {targetEnd?.UtcDateTime:O}."
                                    : $"Pages mounted under '{mountKey}' ({key.Locale}) would stay live until {mountedEnd?.UtcDateTime:O}, after the mount page ends at {targetEnd?.UtcDateTime:O}.",
                                [new ProblemError("/mounted/0", "publishUntilConflict", $"'{page}' is mounted there and ends later") { Entry = page, Locale = key.Locale }]);
                        }
                    }
                }
            }
        }
    }

    /// <summary>When the target is available in a locale's fallback chain: whether it is live there at all, and the last end among its live documents there.</summary>
    private static async ValueTask<(bool Any, DateTimeOffset? End)> AvailabilityAsync(OperationContext ctx, FutureState state,
        IReadOnlyDictionary<Guid, IReadOnlyList<DocumentKey>> docs, Guid target, string? siteId, string locale, CancellationToken ct)
    {
        var chain = EntryLoader.FallbackChain(ctx.Schema, siteId, locale);
        var any = false;
        DateTimeOffset? latest = null;
        foreach (var doc in docs.GetValueOrDefault(target) ?? [])
        {
            if ((siteId is { } site && doc.SiteId is { } docSite && docSite != site) || !chain.Contains(doc.Locale))
            {
                continue;
            }
            any = true;
            if (await state.EffectivePublishUntilAsync(target, doc.Locale, ct).ConfigureAwait(false) is not { } end)
            {
                return (true, null); // no end: it stays live
            }
            if (latest is null || end > latest)
            {
                latest = end;
            }
        }
        return (any, latest);
    }

    private static ProblemException Conflict(OperationContext ctx, EntryRow entry, Guid other, string detail, IReadOnlyList<ProblemError> errors) =>
        Fail.Validation(ValidationReason.PublishUntilConflict, "The change would make an end time impossible", detail,
            "Change the end times so what is needed stays live while it is needed.", errors,
            extensions: new System.Text.Json.Nodes.JsonObject { ["entry"] = entry.Id.ToString(), ["other"] = other.ToString() });
}
