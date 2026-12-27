using System.Globalization;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Events;
using Aronia.Json;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Changesets;

/// <summary>
/// Publishing a changeset, and validating changesets as future published state: a scheduled changeset is validated
/// against the state every change due before it produces, and a change that would make a scheduled changeset fail is
/// refused (<c>breaksScheduled</c>). See docs/spec/03-content-model.md#scheduled-changesets-are-future-published-state.
/// </summary>
internal static class ChangesetPublishing
{
    /// <summary>
    /// The plan of every entry a changeset changes, in entry id order (the order entries are locked in). With
    /// <paramref name="over"/>, entries are read as that future state has them published, and each draft gets the
    /// conflict markers publishing that state would give it. With <paramref name="read"/>, the entries are loaded from
    /// what was read already.
    /// </summary>
    public static async ValueTask<List<EntryPlan>> LoadPlansAsync(OperationContext ctx, ChangesetRow changeset, FutureState? over, bool lockEntries, CancellationToken ct,
        IReadOnlyList<Guid>? entries = null, IReadOnlyDictionary<Guid, EntryInputs>? read = null, DateTimeOffset? at = null)
    {
        // With entries (a page of a diff), only theirs are read: the cost follows the page, not the changeset.
        var ids = entries ?? (await ctx.Content.ListChangesetEntriesAsync(changeset.Id, null, int.MaxValue, ct).ConfigureAwait(false)).Ids;
        if (lockEntries)
        {
            await ctx.Content.LockEntriesAsync(ids, ct).ConfigureAwait(false);
        }
        // Every entry in a fixed number of statements, as loading each would read it (deleted ones included).
        var inputs = read ?? await ctx.Content.GetEntryInputsAsync(ids, ct).ConfigureAwait(false);
        // The inputs have the changes of changesets that aren't published or abandoned. A published one is planned, to validate it again, without its own.
        var byEntry = ids.Where(inputs.ContainsKey).SelectMany(id => inputs[id].Changes).Where(c => c.ChangesetId == changeset.Id).ToLookup(c => c.EntryId);
        var plans = new List<EntryPlan>();
        foreach (var id in ids)
        {
            var loaded = inputs.TryGetValue(id, out var input)
                ? EntryLoader.Load(ctx, input, changeset.Id)
                : throw Fail.NotFound(NotFoundReason.Entry, $"There is no entry '{id}'.");
            var changesFor = byEntry[id].ToList();
            if (over?.Get(id) is { } future)
            {
                loaded = Overlay(loaded, future, ctx.Now);
            }
            if ((at ?? over?.At) is { } moment)
            {
                loaded = TimelineAt(loaded, moment);
            }
            plans.Add(Plan(loaded, changesFor));
        }
        return plans;
    }

    private static EntryPlan Plan(LoadedEntry loaded, IReadOnlyList<ChangeRow> changes)
    {
        var deleted = loaded.Entry.Lifecycle != "active";
        var delete = changes.Any(c => c.Kind == ChangeKinds.Delete);
        var restore = changes.Any(c => c.Kind == ChangeKinds.Restore);
        var create = changes.Any(c => c.Kind == ChangeKinds.Create);
        var published = loaded.AllParts.Where(p => p.Published is not null).ToList();
        IReadOnlyList<PartState> publish = delete ? [] : [.. loaded.AllParts.Where(p => p.HasPending)];
        IReadOnlyList<PartState> unpublish = delete
            ? published
            : changes.Any(c => c.Kind == ChangeKinds.Unpublish && c.Locale is null)
                ? published
                : [.. published.Where(p => !p.IsInvariant && changes.Any(c => c.Kind == ChangeKinds.Unpublish && c.Locale == p.Locale))];
        var lifecycle = delete && !deleted ? "deleted" : restore && deleted ? "active" : loaded.Entry.Lifecycle;
        var activeAfter = lifecycle == "active" && (create ? null : loaded.Entry.CreatedIn) is null;
        HashSet<string> liveLocales = activeAfter
            ? loaded.AllParts
                .Where(p => !unpublish.Any(u => u.Locale == p.Locale) && (p.Published is not null || publish.Any(pub => pub.Locale == p.Locale)))
                .Select(p => p.Locale)
                .ToHashSet(StringComparer.Ordinal)
            : [];
        return new EntryPlan(loaded)
        {
            Publish = publish,
            Unpublish = unpublish,
            Lifecycle = delete && !deleted ? "deleted" : restore && deleted ? "active" : null,
            Create = create,
            Changes = changes,
            // The loader put a recorded move in the layer's view of the placement.
            Move = loaded.Moved && !delete ? loaded.Placement : null,
            Visibility = !delete && loaded.VisibilityChange is { } visibility && visibility != loaded.Entry.Visibility ? visibility : null,
            PublishUntilChanges = delete ? new Dictionary<string, DateTimeOffset?>() : changes
                .Where(c => c.Kind == ChangeKinds.PublishUntil)
                .GroupBy(c => c.Locale ?? PartRow.Invariant)
                .Where(g => liveLocales.Contains(g.Key))
                .ToDictionary(g => g.Key, g => EntryLoader.ParsePublishUntil(g.Last().Payload)),
        };
    }

    /// <summary>
    /// The entry at <paramref name="moment"/>: stored end times at or before it have ended their parts, except that a
    /// changeset due at the same moment as a part's old end time that sets or clears that time is the later will and
    /// keeps the part up. An end-time change due after the old end doesn't bring the part back.
    /// </summary>
    private static LoadedEntry TimelineAt(LoadedEntry loaded, DateTimeOffset moment)
    {
        PartState Decide(PartState part) =>
            part.PublishUntilChanged && part.Part.PublishUntil != moment
                ? part with { PublishUntilChanged = false, PublishUntilChange = null }
                : part;
        loaded = loaded with
        {
            Invariant = Decide(loaded.Invariant),
            Variants = loaded.Variants.ToDictionary(v => v.Key, v => Decide(v.Value), StringComparer.Ordinal),
        };
        return PublishUntilRules.Ended(loaded, moment);
    }

    /// <summary>
    /// An entry loaded in a changeset's layer, read over a future state: its published facts are the future state's,
    /// and each of its drafts is rebased onto it with the same function a publish uses to rebase other drafts
    /// (<see cref="Conflicts.Rebase"/>), so the simulation and the write path agree.
    /// </summary>
    private static LoadedEntry Overlay(LoadedEntry loaded, LoadedEntry future, DateTimeOffset now)
    {
        PartState Rebase(PartState part, PartState? futurePart)
        {
            var row = part.Part with
            {
                PublishedVersionId = futurePart?.Published?.Id,
                PublishedAt = futurePart?.Part.PublishedAt,
                FirstPublishedAt = futurePart?.Part.FirstPublishedAt ?? part.Part.FirstPublishedAt,
                PublishUntil = futurePart?.Part.PublishUntil,
                PublishUntilFailure = futurePart?.Part.PublishUntilFailure,
                PublishUntilRetryAt = futurePart?.Part.PublishUntilRetryAt,
                PublishUntilAttempts = futurePart?.Part.PublishUntilAttempts ?? 0,
            };
            var rebased = part with
            {
                Part = row,
                Published = futurePart?.Published,
                LastPublished = futurePart is null ? part.LastPublished : futurePart.LastPublished,
            };
            if (part.Draft is { } draft && rebased.Base?.Id != part.Base?.Id)
            {
                var schema = part.Schema;
                var outcome = Conflicts.Rebase(schema, schema.Upgrade(draft.Data), draft.ChangedFields, draft.Bases, draft.Conflicts,
                    part.BaseFields, rebased.BaseFields, rebased.Base?.Id, now);
                rebased = rebased with { Draft = draft with { ChangedFields = outcome.ChangedFields, Bases = outcome.Bases, Conflicts = outcome.Conflicts } };
            }
            return rebased;
        }

        var invariant = Rebase(loaded.Invariant, future.Invariant);
        var variants = loaded.Variants.ToDictionary(v => v.Key, v => Rebase(v.Value, future.Variant(v.Key)), StringComparer.Ordinal);
        foreach (var (locale, futurePart) in future.Variants.Where(v => !loaded.Variants.ContainsKey(v.Key)))
        {
            variants[locale] = futurePart with { Draft = null, Layer = loaded.Layer, SharedInChangeset = null };
        }
        return loaded with
        {
            Entry = loaded.Entry with { Lifecycle = future.Entry.Lifecycle, Visibility = future.Entry.Visibility, EffectiveVisibility = future.Entry.EffectiveVisibility },
            Invariant = invariant,
            Variants = variants,
            Placement = loaded.Moved ? loaded.Placement : future.Placement,
        };
    }

    /// <summary>
    /// Validates a changeset over a future state without writing anything: the state with the changeset applied, or the
    /// problem publishing it there would raise. With <paramref name="deciding"/> the actor is who decides that publish (schedules
    /// it), so what it makes more public there is asked of them, as the publish itself asks.
    /// </summary>
    public static async ValueTask<(FutureState? State, Problem? Problem)> SimulateAsync(OperationContext ctx, ChangesetRow changeset, FutureState state, CancellationToken ct,
        bool deciding = false, DateTimeOffset? at = null)
    {
        var (next, problem) = await TrySimulateAsync(ctx, changeset, state, ct, deciding, at).ConfigureAwait(false);
        return (next, problem?.Problem);
    }

    private static ValueTask<(FutureState? State, ProblemException? Problem)> TrySimulateAsync(OperationContext ctx, ChangesetRow changeset, FutureState state, CancellationToken ct,
        bool deciding = false, DateTimeOffset? at = null) =>
        deciding ? RunSimulationAsync(ctx, changeset, state, deciding, at, ct) : ctx.UnobservedAsync(() => RunSimulationAsync(ctx, changeset, state, deciding, at, ct));

    private static async ValueTask<(FutureState? State, ProblemException? Problem)> RunSimulationAsync(OperationContext ctx, ChangesetRow changeset, FutureState state, bool deciding,
        DateTimeOffset? at, CancellationToken ct)
    {
        try
        {
            var moment = at ?? changeset.PublishAt;
            var plans = await LoadPlansAsync(ctx, changeset, state, lockEntries: false, ct, at: moment).ConfigureAwait(false);
            var outcomes = Publisher.Prepare(ctx, plans, changeset.Id);
            var next = state.Clone();
            next.At = moment;
            await Publisher.ValidateAsync(ctx, next, outcomes, changeset.Id, ct, publishMoment: moment).ConfigureAwait(false);
            if (deciding)
            {
                await Publisher.CheckWideningAsync(ctx, next, outcomes, ct, state).ConfigureAwait(false);
                if (state.Entries.Count == 0 || !await ObservePlacesNowAsync(ctx, changeset, ct).ConfigureAwait(false))
                {
                    await Publisher.ObservePlacesAsync(ctx, next, outcomes, ct).ConfigureAwait(false);
                }
            }
            return (next, null);
        }
        catch (ProblemException ex) when (!Fail.IsBusy(ex))
        {
            return (null, ex);
        }
    }

    /// <summary>
    /// Observes where the changeset's entries would be if it were published now, although changesets are scheduled before it. False when it
    /// can't be published without those: then it is what it makes of the state they leave that counts.
    /// </summary>
    private static async ValueTask<bool> ObservePlacesNowAsync(OperationContext ctx, ChangesetRow changeset, CancellationToken ct)
    {
        try
        {
            var outcomes = Publisher.Prepare(ctx, await LoadPlansAsync(ctx, changeset, null, lockEntries: false, ct).ConfigureAwait(false), changeset.Id);
            var now = new FutureState(ctx);
            await Publisher.ValidateAsync(ctx, now, outcomes, changeset.Id, ct).ConfigureAwait(false);
            await Publisher.ObservePlacesAsync(ctx, now, outcomes, ct).ConfigureAwait(false);
            return true;
        }
        catch (ProblemException ex) when (!Fail.IsBusy(ex))
        {
            return false;
        }
    }

    /// <summary>
    /// Refuses a change that would break a scheduled changeset: each one, in the order they come due, is validated over
    /// the future state with the change (<paramref name="with"/>) and without it (<paramref name="without"/>). One that
    /// fails only with the change is broken by it. One that fails either way is already broken by something else (a
    /// schema change, say) and will fail when due; it doesn't block unrelated work. It stops at the first scheduled
    /// changeset the change breaks and throws it, as publishing does; validation's collector keeps that one problem and
    /// looks no further.
    /// </summary>
    /// <param name="rerouted">
    /// The change is a schema plan recomputing the routes of these types and sites. The state without it isn't what the
    /// changeset was valid in: its own pages' patterns and the prefixes are the new ones there already. Every other change
    /// keeps a scheduled changeset's paths free, so a taken one is the plan's doing; and a route the plan moves that fails
    /// (a path reserved, a value its new pattern needs) fails by the plan (<see cref="Rerouted.Covers"/>). Any other failure
    /// gets the usual test: a page of a type the plan doesn't reroute, or in a rerouted site whose route doesn't move (one at
    /// an address reserved since it was scheduled, while only the site's fallback mode changes).
    /// </param>
    public static async ValueTask GuardScheduledAsync(OperationContext ctx, IEnumerable<ChangesetRow> scheduled, FutureState with, FutureState without, CancellationToken ct,
        Rerouted? rerouted = null, bool endTimesChanged = false)
    {
        foreach (var changeset in scheduled)
        {
            if (endTimesChanged && changeset.PublishAt is { } due && ctx.Approvals is not ApprovalPolicy { MayRequire: false })
            {
                await CheckApprovalAtEndAsync(ctx, changeset, with, without, due, ct).ConfigureAwait(false);
            }
            FutureState? withState = null;
            ProblemException? problem = null;
            Exception? withFault = null;
            try
            {
                (withState, problem) = await TrySimulateAsync(ctx, changeset, with, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not ProblemException)
            {
                withFault = ex;
            }
            FutureState? withoutState = null;
            Exception? withoutFault = null;
            try
            {
                (withoutState, _) = await TrySimulateAsync(ctx, changeset, without, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not ProblemException)
            {
                withoutFault = ex;
            }
            if (withFault is not null)
            {
                // A changeset faulty by itself doesn't hold up unrelated work; when only the change makes it fault, it breaks it.
                if (withoutFault is not null || problem is not null || withoutState is null) // both failed, or without already failed as a problem
                {
                    continue;
                }
                var fault = new Problem
                {
                    Code = ProblemCode.Internal,
                    Title = "The scheduled changeset couldn't be validated",
                    Detail = "Validating the scheduled changeset failed with an unexpected error.",
                };
                throw await ChangesetAccess.SeesAsync(ctx, changeset.Id, ct).ConfigureAwait(false)
                    ? BreaksScheduled(changeset, fault, rerouted is not null)
                    : BreaksUnseenScheduled(changeset, fault, rerouted is not null);
            }
            if (withoutFault is not null)
            {
                // The changeset is already faulty without the change, so it can't be broken by it.
                with = withState ?? with;
                continue;
            }
            if (problem is not null && (withoutState is not null || (rerouted is not null && (problem.Problem.Reason == "routeTaken" || rerouted.Covers(problem)))))
            {
                throw await ChangesetAccess.SeesAsync(ctx, changeset.Id, ct).ConfigureAwait(false)
                    ? BreaksScheduled(changeset, problem.Problem, rerouted is not null)
                    : BreaksUnseenScheduled(changeset, problem.Problem, rerouted is not null);
            }
            with = withState ?? with;
            without = withoutState ?? without;
        }
    }

    /// <summary>
    /// Rule 6: where approval is required, a scheduled changeset can't stand to publish at or after the end time of an
    /// entry it holds, because its approval would be stale by then. Checked against the state without the change too, so
    /// only an end time this change introduced breaks it.
    /// </summary>
    private static async ValueTask CheckApprovalAtEndAsync(OperationContext ctx, ChangesetRow changeset, FutureState with, FutureState without,
        DateTimeOffset due, CancellationToken ct)
    {
        if (ctx.Approvals is ApprovalPolicy { MayRequire: false })
        {
            return;
        }
        var subject = await ChangesetReviews.SubjectAsync(ctx, changeset, changeset.ScheduledBy ?? ctx.Actor, ct).ConfigureAwait(false);
        if (ctx.Approvals.Requires(subject) is null)
        {
            return;
        }
        var drafts = await ctx.Content.GetChangesetDraftsAsync(changeset.Id, ct).ConfigureAwait(false);
        var changes = await ctx.Content.GetChangesAsync(changeset.Id, ct).ConfigureAwait(false);
        var ids = drafts.Select(d => d.EntryId)
            .Concat(changes.Select(c => c.EntryId))
            .Distinct().ToList();
        if (ids.Count == 0)
        {
            return;
        }
        var withState = WithoutHorizon(with);
        var withoutState = WithoutHorizon(without);
        await withState.PrefetchPublishUntilAsync(ids, ct).ConfigureAwait(false);
        await withoutState.PrefetchPublishUntilAsync(ids, ct).ConfigureAwait(false);
        var withDocs = await withState.LiveDocumentsAsync(ids, ct).ConfigureAwait(false);
        var withoutDocs = await withoutState.LiveDocumentsAsync(ids, ct).ConfigureAwait(false);
        foreach (var entry in ids)
        {
            var end = await EarliestEndAsync(withState, withDocs.GetValueOrDefault(entry) ?? [], entry, ct).ConfigureAwait(false);
            if (end is not { } at || at > due)
            {
                continue;
            }
            var before = await EarliestEndAsync(withoutState, withoutDocs.GetValueOrDefault(entry) ?? [], entry, ct).ConfigureAwait(false);
            if (before is { } old && old <= due)
            {
                continue; // it was already scheduled at or after that end
            }
            var problem = new Problem
            {
                Code = ProblemCode.Conflict,
                Reason = ReasonRef.From(ConflictReason.ApprovalStale).Reason,
                Title = "The changeset's approval would be stale by then",
                Detail = $"The changeset {ChangesetLabels.Of(changeset)} ({changeset.Id}) is scheduled for {ScheduledFor(changeset)}, at or after the end time of '{entry}' ({at.UtcDateTime:O}), so its approval would no longer cover what it publishes.",
                Hint = "Change the entry's end time so it is later than the changeset's publish time, or unschedule the changeset.",
            };
            throw await ChangesetAccess.SeesAsync(ctx, changeset.Id, ct).ConfigureAwait(false)
                ? BreaksScheduled(changeset, problem, false)
                : BreaksUnseenScheduled(changeset, problem, false);
        }
    }

    /// <summary>
    /// Rule 5 and rule 6 for scheduling a changeset at <paramref name="publishAt"/>: an end time the changeset sets must be
    /// after it, and where approval is required it can't be at or after the end time of an entry the changeset holds.
    /// </summary>
    public static async ValueTask<bool> CheckScheduleAsync(OperationContext ctx, ChangesetRow changeset, DateTimeOffset publishAt, FutureState before, CancellationToken ct)
    {
        var changes = await ctx.Content.GetChangesAsync(changeset.Id, ct).ConfigureAwait(false);
        var setsEnd = false;
        foreach (var change in changes.Where(c => c.Kind == ChangeKinds.PublishUntil))
        {
            if (EntryLoader.ParsePublishUntil(change.Payload) is { } until)
            {
                setsEnd = true;
                if (until <= publishAt)
                {
                    throw Fail.Usage(UsageReason.BadInput, "The end time must be after the time the changeset publishes.",
                        "Set publishUntil later than publishAt, or publish the changeset now.",
                        [new ProblemError("/publishUntil", "badInput", "not after publishAt") { Entry = change.EntryId, Locale = change.Locale }]);
                }
            }
        }
        var subject = await ChangesetReviews.SubjectAsync(ctx, changeset, ctx.Actor, ct).ConfigureAwait(false);
        if (ctx.Approvals.Requires(subject) is null)
        {
            return setsEnd;
        }
        var drafts = await ctx.Content.GetChangesetDraftsAsync(changeset.Id, ct).ConfigureAwait(false);
        var ids = drafts.Select(d => d.EntryId)
            .Concat(changes.Select(c => c.EntryId))
            .Distinct().ToList();
        if (ids.Count == 0)
        {
            return setsEnd;
        }
        var beforeState = WithoutHorizon(before);
        await beforeState.PrefetchPublishUntilAsync(ids, ct).ConfigureAwait(false);
        var beforeDocs = await beforeState.LiveDocumentsAsync(ids, ct).ConfigureAwait(false);
        var endChanges = changes.Where(c => c.Kind == ChangeKinds.PublishUntil)
            .GroupBy(c => c.EntryId)
            .ToDictionary(g => g.Key, g => g.GroupBy(c => c.Locale ?? PartRow.Invariant, StringComparer.Ordinal)
                .ToDictionary(l => l.Key, l => EntryLoader.ParsePublishUntil(l.Last().Payload), StringComparer.Ordinal));
        foreach (var entry in ids)
        {
            var entryChanges = endChanges.GetValueOrDefault(entry) ?? [];
            foreach (var doc in beforeDocs.GetValueOrDefault(entry) ?? [])
            {
                var old = await beforeState.EffectivePublishUntilAsync(entry, doc.Locale, ct).ConfigureAwait(false);
                if (old is not { } at || at > publishAt)
                {
                    continue;
                }
                var kept = false;
                if (at == publishAt)
                {
                    var (invariant, variant) = await beforeState.OwnPublishUntilAsync(entry, doc.Locale, ct).ConfigureAwait(false);
                    if (entryChanges.TryGetValue(PartRow.Invariant, out var newInvariant))
                    {
                        invariant = newInvariant;
                    }
                    if (entryChanges.TryGetValue(doc.Locale, out var newVariant))
                    {
                        variant = newVariant;
                    }
                    var after = invariant is { } a && variant is { } b ? (a < b ? a : b) : invariant ?? variant;
                    kept = after is null || after.Value > publishAt;
                }
                if (kept)
                {
                    continue;
                }
                throw Fail.Conflict(ConflictReason.ApprovalStale,
                    $"The changeset {ChangesetLabels.Of(changeset)} ({changeset.Id}) can't be scheduled for {publishAt.UtcDateTime:O}: '{entry}' ends at {at.UtcDateTime:O}, so the approval would be stale by then.",
                    "Change the entry's end time so it is later than the changeset's publish time, or publish the changeset before it ends.",
                    extensions: new JsonObject { ["changeset"] = changeset.Id.ToString(), ["entry"] = entry.ToString(), ["publishUntil"] = at.ToString("O", CultureInfo.InvariantCulture) });
            }
        }
        return setsEnd;
    }

    /// <summary>The state's stored facts without the timeline's horizon, so an entry's live languages are all seen.</summary>
    private static FutureState WithoutHorizon(FutureState state)
    {
        if (state.At is null)
        {
            return state;
        }
        var copy = state.Clone();
        copy.At = null;
        return copy;
    }

    /// <summary>
    /// The earliest end over every live language of an entry in the state: a language with no end is no limit, and
    /// null means none of its live languages ends. An entry's held draft covers its end time in every live language.
    /// </summary>
    private static async ValueTask<DateTimeOffset?> EarliestEndAsync(FutureState state, IReadOnlyList<DocumentKey> docs, Guid entry, CancellationToken ct)
    {
        DateTimeOffset? earliest = null;
        foreach (var doc in docs)
        {
            if (await state.EffectivePublishUntilAsync(entry, doc.Locale, ct).ConfigureAwait(false) is { } end && (earliest is null || end < earliest))
            {
                earliest = end;
            }
        }
        return earliest;
    }

    private static JsonObject OwnerJson(ActorRef owner) =>
        new() { ["kind"] = owner.Kind.ToString().ToLowerInvariant(), ["id"] = owner.Id, ["client"] = owner.Client };

    /// <summary>
    /// What a schema plan's new routes move: the types whose pattern it changes (every route of their pages), the sites'
    /// locales whose address it changes (canonical routes there: a path prefix, or a host name to or from a host per
    /// locale), and the sites whose fallback routes it may change (their fallback mode or chains, or a locale's address).
    /// </summary>
    public sealed record Rerouted(IReadOnlySet<string> Types, IReadOnlySet<(string Site, string Locale)> Prefixes, IReadOnlySet<string> Fallbacks)
    {
        /// <summary>
        /// Whether a problem came from planning a route the plan moves: any of a rerouted type's, or one at a reserved address
        /// that is canonical in a locale whose prefix moves, or a fallback route in a site whose fallback routes move. A
        /// site's reroute moves nothing else, so other problems of its pages aren't the plan's doing.
        /// </summary>
        internal bool Covers(ProblemException problem) =>
            problem.RoutesOf is var (type, site) && (Types.Contains(type) ||
                (site is not null && problem.ReservedRoute is var (locale, kind) &&
                    (kind == RouteRow.Fallback ? Fallbacks.Contains(site) : Prefixes.Contains((site, locale)))));

        /// <summary>What a plan's reroutes move, from the sites as applied before it (every locale of a rerouted site when unknown).</summary>
        internal static Rerouted Of(ContentSchema code, ContentSchema? applied, IEnumerable<string> types, IEnumerable<string> sites)
        {
            var prefixes = new HashSet<(string, string)>();
            var fallbacks = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in sites)
            {
                if (code.FindSite(id) is not { } site)
                {
                    continue;
                }
                var before = applied?.FindSite(id);
                // A host per locale keeps the default locale's prefix (none) but puts its pages on the locale's own host name.
                var hosts = before is not null && before.UrlStrategy != site.UrlStrategy &&
                    (before.UrlStrategy == UrlStrategy.HostPerLocale || site.UrlStrategy == UrlStrategy.HostPerLocale);
                // A locale the site didn't have gets its addresses with the plan; one whose prefix the default locale's change
                // moves (to or from none) moves them.
                foreach (var locale in site.Locales.Where(l => before is null || hosts || !before.Locales.Contains(l) || before.PathPrefix(l) != site.PathPrefix(l)))
                {
                    prefixes.Add((id, locale));
                }
                if (before is null || before.FallbackRouting != site.FallbackRouting || prefixes.Any(p => p.Item1 == id) ||
                    site.Locales.Any(l => !before.Fallbacks(l).SequenceEqual(site.Fallbacks(l))))
                {
                    fallbacks.Add(id);
                }
            }
            return new Rerouted(types.ToHashSet(StringComparer.Ordinal), prefixes, fallbacks);
        }
    }

    private static string? ScheduledFor(ChangesetRow changeset) => changeset.PublishAt?.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

    /// <summary>
    /// <see cref="BreaksScheduled"/> for an actor who doesn't see the changeset: that one would fail, when it is due and the
    /// kind of failure, and nothing that names it or what it holds.
    /// </summary>
    private static ProblemException BreaksUnseenScheduled(ChangesetRow changeset, Problem problem, bool plan) =>
        Fail.Validation(ValidationReason.BreaksScheduled, "The change would break a scheduled changeset",
            $"A changeset of sites you don't read, scheduled for {ScheduledFor(changeset)}, " +
            (plan ? "couldn't publish with the schema plan's routes when it comes due." : "would fail when it comes due."),
            "Ask someone who reads those sites to unschedule it, or change something else.",
            [new ProblemError("/scheduled", problem.Reason ?? problem.Code.WireName(), "A scheduled changeset would fail")],
            extensions: new JsonObject { ["cause"] = new JsonObject { ["code"] = problem.Code.WireName(), ["reason"] = problem.Reason } });

    private static ProblemException BreaksScheduled(ChangesetRow changeset, Problem problem, bool plan)
    {
        var at = ScheduledFor(changeset);
        var refusal = Fail.Validation(ValidationReason.BreaksScheduled, "The change would break a scheduled changeset",
            plan
                ? $"With the schema plan's routes, the changeset {ChangesetLabels.Of(changeset)} ({changeset.Id}), scheduled for {at}, couldn't publish when it comes due: {problem.Detail}"
                : $"The changeset {ChangesetLabels.Of(changeset)} ({changeset.Id}), scheduled for {at}, would fail when it comes due: {problem.Detail}",
            plan
                ? "Unschedule that changeset and change its pages to fit the new routes, then apply the plan again."
                : "Unschedule that changeset, or make this change in it instead.",
            [new ProblemError($"/scheduled/{changeset.Id}", problem.Reason ?? problem.Code.WireName(), problem.Detail ?? problem.Title), .. problem.Errors],
            new ProblemFix("changesets.unschedule", new JsonObject { ["changeset"] = changeset.Id.ToString() }),
            new JsonObject
            {
                ["changeset"] = new JsonObject { ["id"] = changeset.Id.ToString(), ["title"] = changeset.Title, ["kind"] = changeset.Kind, ["owner"] = OwnerJson(changeset.Owner), ["publishAt"] = changeset.PublishAt?.ToString("O", CultureInfo.InvariantCulture) },
                ["cause"] = new JsonObject { ["code"] = problem.Code.WireName(), ["reason"] = problem.Reason },
            });
        // It repeats the problem, so who may read it is the problem's too.
        return problem.EntrySite is { } site ? Routing.InSite(site, refusal) : refusal;
    }

    /// <summary>
    /// The future state at a scheduled position: what is published now, with every valid scheduled changeset due before
    /// <paramref name="position"/> applied in order (skipping <paramref name="skip"/>).
    /// </summary>
    public static async ValueTask<(FutureState State, List<ChangesetRow> Later)> StateBeforeAsync(OperationContext ctx, (DateTimeOffset At, Guid Id)? position, Guid? skip, CancellationToken ct)
    {
        var scheduled = (await ctx.Content.GetScheduledChangesetsAsync(ct).ConfigureAwait(false)).Where(s => s.Id != skip).ToList();
        var state = new FutureState(ctx);
        var later = new List<ChangesetRow>();
        foreach (var changeset in scheduled)
        {
            if (position is { } p && Before((changeset.PublishAt!.Value, changeset.Id), p))
            {
                var (next, _) = await SimulateAsync(ctx, changeset, state, ct).ConfigureAwait(false);
                state = next ?? state;
            }
            else
            {
                later.Add(changeset);
            }
        }
        if (position is { } at)
        {
            state = state.Clone();
            state.At = at.At;
        }
        return (state, later);
    }

    private static bool Before((DateTimeOffset At, Guid Id) a, (DateTimeOffset At, Guid Id) b) => a.At < b.At || (a.At == b.At && a.Id.CompareTo(b.Id) < 0);

    /// <summary>
    /// Validates a changeset (what <c>changesets.validate</c> and the publish check): its whole future published state,
    /// and that publishing it now breaks no scheduled changeset.
    /// </summary>
    /// <param name="publishing">
    /// The publish itself: whoever publishes a change that makes live content more public needs <c>content.visibility</c>
    /// (<see cref="Publisher.CheckWideningAsync"/>), checked against what is published now, not when it was recorded.
    /// <paramref name="problems"/> switches validation to collect every problem: the entries and routes collect theirs
    /// (see <see cref="Publisher.ValidateAsync"/> and <see cref="Routing.PlanAsync"/>), and this method then reports the
    /// first broken scheduled changeset, as publishing does. Without it the first problem throws.
    /// </param>
    public static async ValueTask<List<EntryOutcome>> ValidateNowAsync(OperationContext ctx, ChangesetRow changeset, bool lockEntries, CancellationToken ct,
        bool publishing = false, ICollection<ChangesetProblem>? problems = null, DateTimeOffset? at = null, IDictionary<Guid, EntryPlan>? merge = null)
    {
        var moment = at ?? (changeset.State == ChangesetStates.Scheduled ? changeset.PublishAt : ctx.Now);
        var plans = await LoadPlansAsync(ctx, changeset, null, lockEntries, ct, at: null).ConfigureAwait(false);
        if (merge is not null)
        {
            for (var i = 0; i < plans.Count; i++)
            {
                if (merge.TryGetValue(plans[i].Before.Entry.Id, out var merged))
                {
                    plans[i] = merged;
                }
            }
        }
        var outcomes = Publisher.Prepare(ctx, plans, changeset.Id);
        var baseline = new FutureState(ctx);
        var state = baseline.Clone();
        try
        {
            await Publisher.ValidateAsync(ctx, state, outcomes, changeset.Id, ct, problems, moment ?? ctx.Now).ConfigureAwait(false);
        }
        catch (ProblemException ex) when (problems is null)
        {
            throw Hinted(ex, outcomes.Count, publishing);
        }
        if (problems is { Count: > 0 })
        {
            return outcomes;
        }
        if (publishing)
        {
            await Publisher.CheckWideningAsync(ctx, state, outcomes, ct).ConfigureAwait(false);
            await Publisher.ObservePlacesAsync(ctx, state, outcomes, ct).ConfigureAwait(false);
        }
        var scheduled = (await ctx.Content.GetScheduledChangesetsAsync(ct).ConfigureAwait(false)).Where(s => s.Id != changeset.Id);
        var endTimesChanged = outcomes.Any(o => o.Plan.PublishUntilChanges.Any(c => c.Value is not null));
        try
        {
            await GuardScheduledAsync(ctx, scheduled, state, baseline, ct, endTimesChanged: endTimesChanged).ConfigureAwait(false);
        }
        catch (ProblemException ex) when (problems is not null && !Fail.IsBusy(ex))
        {
            problems.Add(new ChangesetProblem(ex.Entry, ex.Problem));
        }
        catch (ProblemException ex)
        {
            throw Hinted(ex, outcomes.Count, publishing);
        }
        return outcomes;
    }

    /// <summary>A publish refusal's hint points a changeset with several entries at <c>changesets.validate</c>, which lists every problem.</summary>
    private static ProblemException Hinted(ProblemException ex, int entries, bool publishing)
    {
        const string sentence = "changesets.validate lists every problem.";
        if (!publishing || entries <= 1 || ex.Problem.Hint?.Contains(sentence, StringComparison.Ordinal) == true)
        {
            return ex;
        }
        var hint = string.IsNullOrEmpty(ex.Problem.Hint) ? sentence : $"{ex.Problem.Hint} {sentence}";
        return new ProblemException(ex.Problem with { Hint = hint }) { Entry = ex.Entry };
    }

    /// <summary>
    /// What a changeset's publish asks of whoever decides it without publishing it now: the actor may publish every entry where the
    /// publish leaves it (ADR 0033). With <paramref name="scheduling"/> it will publish as them, so they may delete what it deletes too;
    /// taking it off the schedule and rejecting it publish nothing, and ask that of a limited grant only. Nothing is read for an
    /// actor who may do it everywhere.
    /// </summary>
    public static async ValueTask RequireLimitsAsync(OperationContext ctx, ChangesetRow changeset, CancellationToken ct, bool scheduling = false)
    {
        if (scheduling ? EntryLimits.Unlimited(ctx, [.. ctx.LimitPermissions, Access.Permissions.ContentDelete]) : EntryLimits.Unlimited(ctx))
        {
            return;
        }
        var plans = await LoadPlansAsync(ctx, changeset, null, lockEntries: false, ct).ConfigureAwait(false);
        await EntryLimits.RequirePublishAsync(ctx, Publisher.Prepare(ctx, plans, changeset.Id), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Publishes a changeset in the caller's transaction, under the publish lock and with the changeset row locked:
    /// validates its whole future state, then writes every entry, or nothing. Its drafts are consumed; its structural
    /// changes stay as its record.
    /// </summary>
    public static async ValueTask<ChangesetPublishResult> PublishAsync(OperationContext ctx, ChangesetRow changeset, string? expectedHash, CancellationToken ct)
    {
        var hash = await ChangesetRules.CheckContentHashAsync(ctx, changeset, expectedHash, ct).ConfigureAwait(false);
        // The environment policy's approval, checked before any entry is locked or anything written (every surface,
        // scheduled publishes and plans included).
        await ChangesetReviews.EnsureApprovedAsync(ctx, changeset, hash, ct).ConfigureAwait(false);
        var outcomes = await ValidateNowAsync(ctx, changeset, lockEntries: true, ct, publishing: true, at: changeset.PublishAt).ConfigureAwait(false);
        // Grant limits: the publisher may publish every entry where the publish leaves it (ADR 0033).
        await EntryLimits.RequirePublishAsync(ctx, outcomes, ct).ConfigureAwait(false);
        var drafted = await Publisher.LockSubtreesAsync(ctx, outcomes, ct).ConfigureAwait(false);

        var published = ChangesetRules.Touch(ctx, changeset) with
        {
            State = ChangesetStates.Published,
            PublishedAt = ctx.Now,
            ContentHash = hash,
            Failure = null,
        };
        // Recorded first, so the changeset's own changes no longer count as pending when draft documents are reprojected.
        await ctx.Content.UpdateChangesetAsync(published, ct).ConfigureAwait(false);
        // Who sees it afterwards goes by the sites it had: read before the drafts that name them go.
        await ctx.Content.RecordClosedSitesAsync(changeset.Id, ct).ConfigureAwait(false);
        var publications = await Publisher.WriteAsync(ctx, outcomes, changeset.Id, drafted, ct).ConfigureAwait(false);
        // Its derived routes go with the layer, under the lock whoever derives them holds (ADR 0022, #195).
        await ctx.Content.LockDraftRoutesAsync(changeset.Id, ct).ConfigureAwait(false);
        await ctx.Content.DeleteChangesetContentAsync(changeset.Id, ct).ConfigureAwait(false);

        var entries = publications
            .OrderBy(p => p.EntryId)
            .Select(p => new ChangesetPublishedEntry(p.EntryId, p.After.Entry.Type, p.Published, p.Unpublished, p.After.Entry.Lifecycle,
                [.. Publishing.LiveKeys(ctx.Schema, p.After).Select(k => k.Locale)]))
            .ToList();
        var tags = publications.SelectMany(p => p.CacheTags).Distinct().ToList();
        ctx.Emit(EventTypes.ChangesetPublished, null, changeset.Id, new ChangesetPublishedPayload(changeset.Title, hash, entries) { Kind = changeset.Kind, Owner = changeset.Owner },
            AroniaJson.Context.ChangesetPublishedPayload, tags);

        return new ChangesetPublishResult
        {
            Changeset = await ChangesetViews.BuildAsync(ctx, published, ct).ConfigureAwait(false),
            Entries = [.. publications.OrderBy(p => p.EntryId).Select(p => new ChangesetPublishedEntryInfo(
                p.EntryId, p.After.Entry.Type,
                [.. p.Published.Select(v => new PublishedPartInfo(v.Locale, v.Version, v.Number))],
                p.Unpublished, p.After.Entry.Lifecycle,
                [.. p.Routes.Select(r => new RouteInfo(r.SiteId, r.Locale, r.Path))]))],
            DryRun = ctx.DryRun,
            Warnings = publications.Count > 0 ? [] :
                [new WriteWarning("nothingToPublish", null, "The changeset had no changes, so publishing it changed nothing.")],
        };
    }
}
