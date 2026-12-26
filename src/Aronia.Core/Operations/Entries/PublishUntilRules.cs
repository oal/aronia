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
        var invariant = entry.Invariant.PublishUntil;
        if (!entry.Type.HasVariants || locale is null)
        {
            return invariant;
        }
        var variant = entry.Variant(locale)?.PublishUntil;
        return invariant is { } a && variant is { } b ? (a < b ? a : b) : invariant ?? variant;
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
    public static async ValueTask PrefetchAsync(OperationContext ctx, FutureState state, IEnumerable<EntryOutcome> outcomes, CancellationToken ct)
    {
        var targets = new HashSet<Guid>();
        var ancestors = new HashSet<Guid>();
        var finiteEntries = new HashSet<Guid>();
        var finiteSubtrees = new HashSet<Guid>();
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
            targets.UnionWith(Publishing.RequiredReferences(ctx, after, live).Select(r => r.Ref.Target).Where(id => id != after.Entry.Id));
            if (live.Any(k => Effective(after, k.Locale) is not null))
            {
                finiteEntries.Add(after.Entry.Id);
                if (after.Type.IsTreePage && after.Placement is not null)
                {
                    finiteSubtrees.Add(after.Entry.Id);
                }
            }
            if (after.Type.IsTreePage && after.Placement is not null)
            {
                ancestors.UnionWith(after.Placement.Ancestors);
            }
        }
        if (targets.Count > 0)
        {
            await state.PrefetchPublishUntilAsync(targets, ct).ConfigureAwait(false);
            await state.LiveDocumentsAsync(targets, ct).ConfigureAwait(false);
        }
        if (ancestors.Count > 0)
        {
            await state.PrefetchPublishUntilAsync(ancestors, ct).ConfigureAwait(false);
        }
        if (finiteEntries.Count > 0)
        {
            await state.PrefetchReferrersAsync(finiteEntries, ct).ConfigureAwait(false);
            var referrers = await state.RequiredReferrersAsync(finiteEntries, ct).ConfigureAwait(false);
            var referrerIds = referrers.Select(r => r.FromEntryId).ToHashSet();
            if (referrerIds.Count > 0)
            {
                await state.PrefetchPublishUntilAsync(referrerIds, ct).ConfigureAwait(false);
                await state.LiveDocumentsAsync(referrerIds, ct).ConfigureAwait(false);
            }
        }
        if (finiteSubtrees.Count > 0)
        {
            var subtrees = await state.SubtreesAsync(finiteSubtrees, ct).ConfigureAwait(false);
            var descendants = subtrees.Values.SelectMany(ids => ids).ToHashSet();
            if (descendants.Count > 0)
            {
                await state.PrefetchPublishUntilAsync(descendants, ct).ConfigureAwait(false);
                await state.LiveDocumentsAsync(descendants, ct).ConfigureAwait(false);
            }
        }
    }

    public static async ValueTask ValidateAsync(OperationContext ctx, FutureState state, EntryOutcome outcome,
        IReadOnlyList<(DocumentKey Key, ReferenceOccurrence Ref)> required, CancellationToken ct)
    {
        var after = outcome.After;
        var before = outcome.Before;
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
        await CheckLaterPublishAsync(ctx, state, outcome, required, ct).ConfigureAwait(false);
    }

    /// <summary>Rule 7: a time is refused when the unpublish it names would be refused then. Content that ends no later doesn't count.</summary>
    private static async ValueTask CheckSetAsync(OperationContext ctx, FutureState state, EntryOutcome outcome, IReadOnlyList<(DocumentKey Key, ReferenceOccurrence Ref)> required,
        IReadOnlyDictionary<string, DateTimeOffset?> changes, CancellationToken ct)
    {
        var after = outcome.After;
        var entry = after.Entry;
        var sites = entry.SiteId is { } s ? [s] : (IReadOnlyList<string>)ctx.Schema.Sites.Select(x => x.Id).ToList();
        foreach (var (locale, until) in changes)
        {
            if (until is not { } at)
            {
                continue;
            }
            var invariant = locale == PartRow.Invariant;
            // Live content requires the entry.
            var referrers = await state.RequiredReferrersAsync([entry.Id], ct).ConfigureAwait(false);
            if (referrers.Count > 0)
            {
                var referrerIds = referrers.Select(r => r.FromEntryId).Distinct().ToList();
                await state.PrefetchPublishUntilAsync(referrerIds, ct).ConfigureAwait(false);
                var docs = await state.LiveDocumentsAsync(referrerIds, ct).ConfigureAwait(false);
                var blocking = new List<(ReferenceRow Row, DocumentKey Doc)>();
                foreach (var row in referrers)
                {
                    foreach (var doc in docs.GetValueOrDefault(row.FromEntryId) ?? [])
                    {
                        if (row.FromLocale.Length > 0 && row.FromLocale != doc.Locale)
                        {
                            continue;
                        }
                        if (!invariant && doc.Locale != locale)
                        {
                            continue;
                        }
                        if (await state.EffectivePublishUntilAsync(row.FromEntryId, doc.Locale, ct).ConfigureAwait(false) is { } referrerEnd && referrerEnd <= at)
                        {
                            continue; // ends no later, so it doesn't count
                        }
                        blocking.Add((row, doc));
                    }
                }
                if (blocking.Count > 0)
                {
                    throw Fail.Validation(ValidationReason.Referenced, "The entry is still required at its end time",
                        $"Published content would require '{entry.Id}' at {at.UtcDateTime:O}: {string.Join("; ", blocking.Select(b => $"'{b.Row.FieldPath}' of '{b.Row.FromEntryId}' ({b.Doc.Locale})").Distinct())}.",
                        "Change or end those entries no later than this time, or remove the references first.",
                        [.. blocking.Select((b, i) => new ProblemError($"/referrers/{i}", "referenced",
                            $"'{b.Row.FieldPath}' of entry '{b.Row.FromEntryId}' requires it in '{b.Doc.Locale}'") { Entry = b.Row.FromEntryId, Locale = b.Doc.Locale })]);
                }
            }
            // It has live pages below it.
            if (after.Type.IsPage && entry.SiteId is { } siteId)
            {
                var live = state.LiveKeys(after);
                foreach (var key in live)
                {
                    if (!invariant && key.Locale != locale)
                    {
                        continue;
                    }
                    var children = await state.RoutedChildrenAsync(entry.Id, siteId, key.Locale, ct).ConfigureAwait(false);
                    if (children.Count == 0)
                    {
                        continue;
                    }
                    await state.PrefetchPublishUntilAsync(children, ct).ConfigureAwait(false);
                    var blocking = new List<Guid>();
                    foreach (var child in children)
                    {
                        if (await state.EffectivePublishUntilAsync(child, key.Locale, ct).ConfigureAwait(false) is { } childEnd && childEnd <= at)
                        {
                            continue;
                        }
                        blocking.Add(child);
                    }
                    if (blocking.Count > 0)
                    {
                        throw Fail.Validation(ValidationReason.LiveChildren, "The page still has live children at its end time",
                            $"{blocking.Count} published page(s) sit under '{entry.Id}' in '{key.Locale}' at {at.UtcDateTime:O} ({string.Join(", ", blocking)}).",
                            "Give those pages an end time no later than this one, or move them elsewhere first.",
                            [.. blocking.Select((c, i) => new ProblemError($"/children/{i}", "liveChildren", $"Entry '{c}' is a live child in '{key.Locale}'") { Entry = c, Locale = key.Locale })]);
                    }
                }
            }
            // Something is mounted on it.
            if (after.Type.IsTreePage)
            {
                foreach (var site in sites)
                {
                    var anchors = (await ctx.Content.GetAnchorsAsync(site, ct).ConfigureAwait(false))
                        .Where(a => a.Kind == RouteRow.Mount && a.EntryId == entry.Id && (invariant || a.Locale == locale)).ToList();
                    foreach (var anchor in anchors)
                    {
                        var mounted = await ctx.Content.GetAnchoredEntriesAsync(site, anchor.Locale, anchor.AnchorKey!, null, 1000, ct).ConfigureAwait(false);
                        if (mounted.Count == 0)
                        {
                            continue;
                        }
                        await state.PrefetchPublishUntilAsync(mounted, ct).ConfigureAwait(false);
                        var blocking = new List<(Guid Entry, string Locale)>();
                        foreach (var page in mounted)
                        {
                            if (await state.EffectivePublishUntilAsync(page, anchor.Locale, ct).ConfigureAwait(false) is { } pageEnd && pageEnd <= at)
                            {
                                continue;
                            }
                            blocking.Add((page, anchor.Locale));
                        }
                        if (blocking.Count > 0)
                        {
                            throw Fail.Validation(ValidationReason.MountInUse, "The mount would disappear while pages below it are live at its end time",
                                $"Published pages are mounted under '{anchor.Path}' in '{site}' ({anchor.Locale}) at {at.UtcDateTime:O}: {string.Join(", ", blocking.Select(b => $"'{b.Entry}'"))}.",
                                "Give those pages an end time no later than this one, or point the mount elsewhere first.",
                                [.. blocking.Select((b, i) => new ProblemError($"/mounted/{i}", "mountInUse", $"Entry '{b.Entry}' is mounted there") { Entry = b.Entry, Locale = b.Locale })]);
                        }
                    }
                }
            }
            // A mount settings singleton whose unpublish would take away a mount that live pages hang under.
            if (entry.SiteId is { } settingsSite)
            {
                foreach (var mountedType in ctx.Schema.Types.Where(t => t.Route?.Mount is not null && t.Route.AnchorKey is not null
                    && MountSettingsType(t) == after.Type.Key))
                {
                    var key = mountedType.Route!.AnchorKey;
                    var anchors = (await ctx.Content.GetAnchorsAsync(settingsSite, ct).ConfigureAwait(false))
                        .Where(a => a.Kind == RouteRow.Mount && a.AnchorKey == key && (invariant || a.Locale == locale)).ToList();
                    foreach (var anchor in anchors)
                    {
                        var mounted = await ctx.Content.GetAnchoredEntriesAsync(settingsSite, anchor.Locale, key!, null, 1000, ct).ConfigureAwait(false);
                        await state.PrefetchPublishUntilAsync(mounted, ct).ConfigureAwait(false);
                        var blocking = new List<(Guid Entry, string Locale)>();
                        foreach (var page in mounted)
                        {
                            if (await state.EffectivePublishUntilAsync(page, anchor.Locale, ct).ConfigureAwait(false) is { } pageEnd && pageEnd <= at)
                            {
                                continue;
                            }
                            blocking.Add((page, anchor.Locale));
                        }
                        if (blocking.Count > 0)
                        {
                            throw Fail.Validation(ValidationReason.MountInUse, "The mount would disappear while pages below it are live at its end time",
                                $"Published pages are mounted under '{anchor.Path}' in '{settingsSite}' ({anchor.Locale}) at {at.UtcDateTime:O}: {string.Join(", ", blocking.Select(b => $"'{b.Entry}'"))}.",
                                "Give those pages an end time no later than this one, or point the mount elsewhere first.",
                                [.. blocking.Select((b, i) => new ProblemError($"/mounted/{i}", "mountInUse", $"Entry '{b.Entry}' is mounted there") { Entry = b.Entry, Locale = b.Locale })]);
                        }
                    }
                }
            }
        }

        static string? MountSettingsType(ContentTypeSchema type) => type.Route?.Mount?.SettingsType;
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
        var ancestors = after.Type.IsTreePage && after.Placement is not null ? after.Placement.Ancestors.ToList() : [];
        IReadOnlyList<Guid> descendants = entryEnds && after.Type.IsTreePage && after.Placement is not null
            ? [.. (await state.SubtreesAsync([entry.Id], ct).ConfigureAwait(false))[entry.Id]]
            : [];
        await state.PrefetchPublishUntilAsync(targetIds.Concat(referrerIds).Concat(ancestors).Concat(descendants), ct).ConfigureAwait(false);
        var docs = (await state.LiveDocumentsAsync(targetIds.Concat(referrerIds).Concat(descendants).Distinct().ToList(), ct).ConfigureAwait(false));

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
                    $"'{reference.Path}' of '{entry.Id}' would require '{reference.Target}', which ends at {target.End?.UtcDateTime:O}, before '{entry.Id}' ends at {referrerEnd?.UtcDateTime:O}.",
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
                        $"'{row.FieldPath}' of '{row.FromEntryId}' ({doc.Locale}) would require '{entry.Id}', which ends at {target.End?.UtcDateTime:O}, before '{row.FromEntryId}' ends at {referrerEnd?.UtcDateTime:O}.",
                        [new ProblemError($"/referrers/0", "publishUntilConflict", $"'{row.FieldPath}' of '{row.FromEntryId}' requires an entry that ends sooner")
                        {
                            Entry = row.FromEntryId, Locale = doc.Locale, Target = entry.Id,
                        }]);
                }
            }
        }

        if (after.Type.IsTreePage && after.Placement is not null)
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
                            $"The page '{entry.Id}' would stay live until {pageEnd?.UtcDateTime:O}, after its parent '{ancestor}' ends at {ancestorEnd?.UtcDateTime:O}.",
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
                            $"The page '{entry.Id}' would end at {pageEnd?.UtcDateTime:O}, before the live child '{descendant}' ends at {descendantEnd?.UtcDateTime:O} ({doc.Locale}).",
                            [new ProblemError("/children/0", "publishUntilConflict", $"'{descendant}' is a live child in '{doc.Locale}' that ends later")
                            {
                                Entry = descendant, Locale = doc.Locale,
                            }]);
                    }
                }
            }
        }

        // Mounts: a mounted page can't outlive its mount target, and a mount target that ends can't leave live pages below it.
        if (after.Entry.SiteId is { } siteId)
        {
            foreach (var key in live)
            {
                if (ctx.Schema.FindSite(siteId) is not { } site)
                {
                    break;
                }
                var pageEnd = Effective(after, key.Locale);
                // The outcome is a mounted page: its mount target is the page the settings point to.
                if (after.Type.Route?.Mount is { } mount)
                {
                    if (await state.MountAsync(site, key.Locale, mount.SettingsType!, mount.Field!, ct).ConfigureAwait(false) is { } mounted)
                    {
                        var targetEnd = await state.EffectivePublishUntilAsync(mounted.Page, key.Locale, ct).ConfigureAwait(false);
                        if (Earlier(targetEnd, pageEnd))
                        {
                            throw Conflict(ctx, entry, mounted.Page,
                                $"The mounted page '{entry.Id}' would stay live until {pageEnd?.UtcDateTime:O}, after its mount page '{mounted.Page}' ends at {targetEnd?.UtcDateTime:O}.",
                                [new ProblemError("/entry", "publishUntilConflict", $"The mount page '{mounted.Page}' ends sooner") { Entry = entry.Id, Locale = key.Locale, Target = mounted.Page }]);
                        }
                    }
                }
                // The outcome is a mount settings singleton: pages mounted below its target can't outlive the target.
                foreach (var mountedType in ctx.Schema.Types.Where(t => t.Route?.Mount is not null && t.Route.AnchorKey is not null && t.Route.Mount.SettingsType == after.Type.Key))
                {
                    var mountKey = mountedType.Route!.AnchorKey!;
                    var anchor = (await state.StoredAnchorsAsync(site.Id, ct).ConfigureAwait(false))
                        .FirstOrDefault(a => a.Kind == RouteRow.Mount && a.AnchorKey == mountKey && a.Locale == key.Locale);
                    if (anchor is null)
                    {
                        continue;
                    }
                    var mounted = await ctx.Content.GetAnchoredEntriesAsync(site.Id, key.Locale, mountKey, null, 1000, ct).ConfigureAwait(false);
                    if (mounted.Count == 0)
                    {
                        continue;
                    }
                    await state.PrefetchPublishUntilAsync(mounted, ct).ConfigureAwait(false);
                    var target = await state.MountAsync(site, key.Locale, after.Type.Key, mountedType.Route!.Mount!.Field!, ct).ConfigureAwait(false);
                    var targetEnd = target is { } t ? await state.EffectivePublishUntilAsync(t.Page, key.Locale, ct).ConfigureAwait(false) : (DateTimeOffset?)null;
                    foreach (var page in mounted)
                    {
                        var mountedEnd = await state.EffectivePublishUntilAsync(page, key.Locale, ct).ConfigureAwait(false);
                        if (Earlier(targetEnd, mountedEnd))
                        {
                            throw Conflict(ctx, entry, page,
                                $"Pages mounted under '{anchor.Path}' ({key.Locale}) would stay live until {mountedEnd?.UtcDateTime:O}, after the mount page ends at {targetEnd?.UtcDateTime:O}.",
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
