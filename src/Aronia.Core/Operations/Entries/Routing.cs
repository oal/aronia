using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// Routes from route patterns (docs/spec/03-content-model.md#routes, ADR 0016): planning a publish's routes against the
/// future state, refusing collisions (subtree moves and anchor moves included), and writing them with their redirects.
/// A tree page's route is a full path under its parent's; any other page's is its anchor (a mount page chosen in a site
/// singleton, or a prefix ending in a referenced entry's slug) plus the rest, so moving an anchor changes one row.
/// </summary>
internal static class Routing
{
    /// <summary>How long a redirect from route history resolves (docs/spec/05-storage.md#retention-and-maintenance).</summary>
    public static readonly TimeSpan RedirectRetention = TimeSpan.FromDays(3 * 365);

    public static DateTimeOffset RedirectExpiry(OperationContext ctx) => ctx.Now + RedirectRetention;

    /// <summary>The id of a stored reference value (<c>{ "id", "type" }</c>), or null.</summary>
    public static Guid? RefId(JsonNode? value) =>
        value is JsonObject reference && Guid.TryParse((string?)reference["id"], out var id) ? id : null;

    // Planning

    /// <summary>
    /// Plans every route of a publish, in an order where each route can use the ones it depends on: tree pages from the
    /// root down (their parent's route), then other pages (their mounts), then manual redirects. Collisions are checked
    /// once everything is planned, and then the moves the publish causes (subtrees and anchors) with the pages those bring to a
    /// redirect's path. Without
    /// <paramref name="problems"/> it throws the first problem found; with one it collects every route check's problem
    /// (each page's reserved and taken checks, and each redirect). Paths that can't be planned at all end the phase once every page
    /// that doesn't depend on one of them was tried, and the move checks still stop at the first problem.
    /// </summary>
    public static async ValueTask PlanAsync(OperationContext ctx, FutureState state, IReadOnlyList<EntryOutcome> outcomes, CancellationToken ct,
        ICollection<ChangesetProblem>? problems = null)
    {
        // The publish's pages' and their parents' stored routes, read at once (the moves and collisions below compare against them).
        var pages = outcomes.Where(o => o.After.Type.IsPage).Select(o => o.After).ToList();
        await state.PrefetchRoutesAsync([.. pages.Select(p => p.Entry.Id), .. outcomes.Count > 1 ? pages.Select(p => p.CurrentParent).OfType<Guid>() : []], ct).ConfigureAwait(false);
        var follow = state.Entries.Count == outcomes.Count ? [] : Followers(state, outcomes);
        var depths = new Dictionary<Guid, int>();
        var trees = outcomes.Select(o => o.After).Concat(follow).Where(e => e.Type.IsTreePage).ToList();
        foreach (var page in trees)
        {
            await state.DepthAsync(page.Entry.Id, depths, ct).ConfigureAwait(false);
        }
        // From the top: the page named is the first that is too deep, not one below it.
        foreach (var page in trees.OrderBy(e => depths[e.Entry.Id]))
        {
            var depth = depths[page.Entry.Id];
            if (depth > RoutePaths.MaxDepth && !state.Reroutes && !(depth <= await state.WasDepthAsync(page, ct).ConfigureAwait(false)))
            {
                // Before any path is worked out from those above it, and the end of the phase as a path that can't be is.
                var refusal = TooDeep(page.Entry.Id, page.Entry.Id);
                if (problems is null)
                {
                    throw refusal;
                }
                problems.Add(new ChangesetProblem(refusal.Entry, refusal.Problem));
                return;
            }
        }
        var ordered = outcomes
            .OrderBy(o => o.After.Type.IsTreePage ? 0 : o.After.Type.IsPage ? 1 : 2)
            .ThenBy(o => depths.GetValueOrDefault(o.After.Entry.Id))
            .ThenBy(o => o.After.Entry.Id)
            .ToList();
        var followed = new List<(Guid Entry, IReadOnlyList<RouteRow> Moved)>();
        var anchors = new Dictionary<(string, string, string, Guid?), string?>();
        var following = new Queue<LoadedEntry>(follow.OrderBy(e => e.Type.IsTreePage ? 0 : 1).ThenBy(e => depths.GetValueOrDefault(e.Entry.Id)));
        var unplanned = new HashSet<Guid>();
        var treeFailed = false;
        foreach (var outcome in ordered.Where(o => o.After.Type.IsPage))
        {
            await FollowAsync(before: outcome.After).ConfigureAwait(false);
            // Without its parent's path a page has none, which says nothing of the page. The other pages may hang off any tree page
            // (a mount), so they are left alone once one failed.
            if (outcome.After.Type.IsTreePage ? outcome.After.CurrentParent is { } parent && unplanned.Contains(parent) : treeFailed)
            {
                unplanned.Add(outcome.After.Entry.Id);
                continue;
            }
            var (routes, failed) = await TryNamedAsync(outcome, () => PlanEntryAsync(ctx, state, outcome.After, ct), problems).ConfigureAwait(false);
            if (failed)
            {
                unplanned.Add(outcome.After.Entry.Id);
                treeFailed |= outcome.After.Type.IsTreePage;
                continue;
            }
            outcome.Routes = routes;
        }
        if (unplanned.Count > 0)
        {
            // Working out the paths comes first: the checks below compare all of them.
            return;
        }
        await FollowAsync(before: null).ConfigureAwait(false);
        // Who holds each planned path in storage, read at once.
        await state.PrefetchHoldersAsync(ordered.SelectMany(o => o.Routes).Where(r => r.Kind == RouteRow.Canonical).Concat(followed.SelectMany(f => f.Moved))
            .SelectMany(r => state.StoredPaths(r.SiteId, r.Locale, r.Path), (r, path) => (r.SiteId, r.Locale, path)), ct).ConfigureAwait(false);
        foreach (var outcome in ordered.Where(o => o.After.Type.IsPage))
        {
            await TryNamedAsync(outcome, () => CheckReservedAsync(ctx, state, outcome, ct), problems).ConfigureAwait(false);
            await TryNamedAsync(outcome, () => CheckTakenAsync(state, outcome, ct), problems).ConfigureAwait(false);
        }
        foreach (var (entry, moved) in followed)
        {
            await CheckFollowedAsync(ctx, state, entry, moved, ct).ConfigureAwait(false);
        }
        foreach (var outcome in ordered.Where(o => o.After.Type.IsRedirect))
        {
            var (redirects, failed) = await TryNamedAsync(outcome, () => PlanRedirectAsync(ctx, state, outcome.After, outcome.Plan.Publish.Count > 0, ct), problems).ConfigureAwait(false);
            if (!failed)
            {
                outcome.Redirects = redirects;
            }
        }
        if (problems is { Count: > 0 })
        {
            return;
        }
        try
        {
            await CheckMovesAsync(ctx, state, outcomes, followed, ct).ConfigureAwait(false);
        }
        catch (ProblemException ex) when (problems is not null && !Fail.IsBusy(ex))
        {
            problems.Add(new ChangesetProblem(ex.Entry, ex.Problem));
            return;
        }
        await CheckRedirectsAsync(state, ordered, problems, ct).ConfigureAwait(false);

        // Tree pages go by depth and before the others, as the publish's own do, so each finds its parent or mount where it will be.
        async ValueTask FollowAsync(LoadedEntry? before)
        {
            while (following.TryPeek(out var next) && (before is null || Order(next).CompareTo(Order(before)) < 0))
            {
                following.Dequeue();
                if (await FollowRoutesAsync(state, next.Entry.Id, anchors, ct).ConfigureAwait(false) is { Count: > 0 } moved)
                {
                    followed.Add((next.Entry.Id, moved));
                }
            }
        }

        (int, int) Order(LoadedEntry page) => (page.Type.IsTreePage ? 0 : 1, depths.GetValueOrDefault(page.Entry.Id));
    }

    /// <summary>
    /// The pages that earlier changes in the state planned routes for (a changeset scheduled before, or the publish it is laid
    /// over) and that this one can move without changing them: those in its sites' trees or below their mounts, and those below a prefix of an
    /// entry it changes.
    /// </summary>
    private static List<LoadedEntry> Followers(FutureState state, IReadOnlyList<EntryOutcome> outcomes)
    {
        var own = outcomes.Select(o => o.After.Entry.Id).ToHashSet();
        var trees = outcomes.Where(o => o.After.Type.IsTreePage).Select(o => o.After.Entry.SiteId).ToHashSet();
        var mounts = outcomes.Where(o => o.After.Type.IsTreePage || o.After.Type.IsSingleton).Select(o => o.After.Entry.SiteId).ToHashSet();
        return [.. state.Entries.Values.Where(e => !own.Contains(e.Entry.Id) && state.PlannedRoutes(e.Entry.Id) is { Count: > 0 } routes &&
            (e.Type.IsTreePage ? trees.Contains(e.Entry.SiteId)
                : routes.Any(r => r.AnchorKey is not null && (r.AnchorEntryId is { } anchor ? own.Contains(anchor) : mounts.Contains(e.Entry.SiteId)))))];
    }

    /// <summary>Moves a page's planned canonical routes to where its parent or its anchor is now, and says which of them moved.</summary>
    /// <param name="anchors">
    /// Where each anchor is, worked out once however many pages are below it. The pages below one come after every page the change
    /// plans and every tree page that follows, so it stays there.
    /// </param>
    private static async ValueTask<List<RouteRow>> FollowRoutesAsync(FutureState state, Guid entry, Dictionary<(string, string, string, Guid?), string?> anchors, CancellationToken ct)
    {
        var moved = new List<RouteRow>();
        var routes = state.PlannedRoutes(entry)!.ToList();
        for (var i = 0; i < routes.Count; i++)
        {
            if (routes[i] is not { Kind: RouteRow.Canonical } route)
            {
                continue;
            }
            // Without a parent or a mount in the locale any more the page has no URL, which is refused where that is taken away.
            var now = route;
            if (route.AnchorKey is { } key)
            {
                var id = (route.SiteId, route.Locale, key, route.AnchorEntryId);
                if (!anchors.TryGetValue(id, out var anchor))
                {
                    anchors[id] = anchor = await state.AnchorPathAsync(route.SiteId, route.Locale, key, route.AnchorEntryId, route.AnchorPath, ct).ConfigureAwait(false);
                }
                if (anchor is not null)
                {
                    now = route with { Path = RouteRow.Join(anchor, route.StoredPath), AnchorPath = anchor };
                }
            }
            else if (state.Get(entry) is { Type.IsTreePage: true, CurrentParent: { } parent } &&
                await state.CanonicalRouteAsync(route.SiteId, route.Locale, parent, ct).ConfigureAwait(false) is { } above)
            {
                now = route with { Path = RouteRow.Join(above.Path, route.Path[(route.Path.LastIndexOf('/') + 1)..]) };
            }
            if (now.Path != route.Path)
            {
                routes[i] = now;
                moved.Add(now);
            }
        }
        if (moved.Count > 0)
        {
            state.SetRoutes(entry, routes);
        }
        return moved;
    }

    /// <summary>Refuses to move a page an earlier change planned (<see cref="FollowRoutesAsync"/>) to a reserved address or another page's path.</summary>
    private static async ValueTask CheckFollowedAsync(OperationContext ctx, FutureState state, Guid entry, IReadOnlyList<RouteRow> moved, CancellationToken ct)
    {
        foreach (var route in moved)
        {
            await EnsureLengthAsync(state, route, entry, "/sys/url", ct).ConfigureAwait(false);
            if (ReservedAddresses.Check(ctx, route, entry, "/sys/url", $"The change moves entry '{entry}' to") is { } reserved)
            {
                throw new ProblemException(reserved.Problem) { Entry = entry };
            }
            if (await state.RouteHolderAsync(route.SiteId, route.Locale, route.Path, entry, ct).ConfigureAwait(false) is { } holder)
            {
                throw RouteTaken(route, holder, entry, $"The change moves entry '{entry}' to '{route.Path}' in '{route.SiteId}' ({route.Locale}), which belongs to entry '{holder}'.",
                    "Change one of the slugs, or move the pages apart.", "/sys/url");
            }
        }
    }

    /// <summary>
    /// Runs a planning step named for its entry. Without a collector the first problem is thrown; with one it is added to
    /// the collector and <c>Failed</c> says the step didn't finish.
    /// </summary>
    private static async ValueTask<(T Value, bool Failed)> TryNamedAsync<T>(EntryOutcome outcome, Func<ValueTask<T>> planning, ICollection<ChangesetProblem>? problems)
    {
        try
        {
            return (await Named(outcome, planning()).ConfigureAwait(false), false);
        }
        catch (ProblemException ex) when (problems is not null && !Fail.IsBusy(ex))
        {
            problems.Add(Collected(outcome, ex));
            return (default!, true);
        }
    }

    /// <summary><see cref="TryNamedAsync{T}"/> for a planning step with no result of its own.</summary>
    private static async ValueTask<bool> TryNamedAsync(EntryOutcome outcome, Func<ValueTask> planning, ICollection<ChangesetProblem>? problems)
    {
        try
        {
            await Named(outcome, planning()).ConfigureAwait(false);
            return false;
        }
        catch (ProblemException ex) when (problems is not null && !Fail.IsBusy(ex))
        {
            problems.Add(Collected(outcome, ex));
            return true;
        }
    }

    private static ChangesetProblem Collected(EntryOutcome outcome, ProblemException ex)
    {
        var named = Name(outcome, ex);
        return new ChangesetProblem(named.Entry, named.Problem);
    }

    /// <summary>A problem planning one entry's routes names that entry (as <see cref="Publisher.ValidateAsync"/> does), and its type and site.</summary>
    private static async ValueTask<T> Named<T>(EntryOutcome outcome, ValueTask<T> planning)
    {
        try
        {
            return await planning.ConfigureAwait(false);
        }
        catch (ProblemException ex) when (!Fail.IsBusy(ex) && (ex.Entry is null || ex.RoutesOf is null))
        {
            throw Name(outcome, ex);
        }
    }

    private static ProblemException Name(EntryOutcome outcome, ProblemException ex) =>
        new(ex.Problem with { EntrySite = ex.Problem.EntrySite ?? outcome.After.Entry.SiteId }) { Entry = ex.Entry ?? outcome.After.Entry.Id, RoutesOf = ex.RoutesOf ?? (outcome.After.Entry.Type, outcome.After.Entry.SiteId), ReservedRoute = ex.ReservedRoute };

    private static async ValueTask Named(EntryOutcome outcome, ValueTask planning)
    {
        try
        {
            await planning.ConfigureAwait(false);
        }
        catch (ProblemException ex) when (!Fail.IsBusy(ex) && (ex.Entry is null || ex.RoutesOf is null))
        {
            throw Name(outcome, ex);
        }
    }

    /// <summary>
    /// A page's routes in the future state: its canonical route in each locale where it will be live, and, when the
    /// site's fallback-routing mode isn't <c>none</c>, a fallback route in each other locale whose chain reaches a live one.
    /// </summary>
    private static async ValueTask<List<RouteRow>> PlanEntryAsync(OperationContext ctx, FutureState state, LoadedEntry after, CancellationToken ct)
    {
        var entry = after.Entry;
        var routes = new List<RouteRow>();
        if (entry.SiteId is not { } siteId || ctx.Schema.FindSite(siteId) is not { } site)
        {
            state.SetRoutes(entry.Id, routes);
            return routes;
        }
        var live = state.LiveKeys(after).Select(k => k.Locale).ToHashSet(StringComparer.Ordinal);
        foreach (var locale in site.Locales)
        {
            if (live.Contains(locale))
            {
                routes.Add((await PathAsync(ctx, state, after, site, locale, locale, fallback: false, ct).ConfigureAwait(false))!);
            }
            else if (site.FallbackRouting != FallbackRouting.None && site.Fallbacks(locale).FirstOrDefault(live.Contains) is { } source &&
                await PathAsync(ctx, state, after, site, locale, source, fallback: true, ct).ConfigureAwait(false) is { } fallback)
            {
                routes.Add(fallback with { Kind = RouteRow.Fallback, Status = site.FallbackRouting == FallbackRouting.Redirect ? 302 : null });
            }
        }
        state.SetRoutes(entry.Id, routes);
        return routes;
    }

    /// <summary>What to do about a retired field or type a route needs (ARN0040 when the model is built).</summary>
    private const string RetiredHint = "take it out of the route pattern in the model, or remove [Retired].";

    /// <summary>What to do when a site has no page to mount a collection under, and what being retired leaves nobody able to do.</summary>
    private static string MountHint(ContentSchema schema, RouteToken mount)
    {
        var settings = schema.FindType(mount.SettingsType!);
        var field = settings?.FindField(mount.Field!);
        var set = $"Publish the site's '{mount.SettingsType}' with '{mount.Field}' set to a published page.";
        if (settings is { Retired: true })
        {
            return $"{set} '{settings.Key}' is retired, so if there is none nobody can create one: {RetiredHint}";
        }
        if (field is { Retired: true })
        {
            return $"Publish the site's '{mount.SettingsType}' and the page '{mount.Field}' points to. The field is retired, so if it is empty nobody can set it: {RetiredHint}";
        }
        return RetiredNeeds.AllRetired(schema, field) is { Count: > 0 } pages
            ? $"{set} {Retired(pages.Select(p => p.Key))}, so if there is none nobody can create one: {RetiredHint}"
            : set;
    }

    /// <summary>
    /// What to do when a page's reference gives its route no segment. The reference can be retired, and so can the field the
    /// segment comes from, on each type the reference can point to.
    /// </summary>
    private static string ReferenceHint(ContentSchema schema, ContentTypeSchema type, RouteToken reference)
    {
        var own = type.FindField(reference.Field!);
        var segments = (own?.Targets ?? [])
            .Where(t => schema.FindType(t)?.FindField(reference.TargetField!) is { Retired: true })
            .Select(t => $"{t}.{reference.TargetField}")
            .ToList();
        List<string> retired = [];
        if (own is { Retired: true })
        {
            retired.Add($"{Retired([$"{type.Key}.{own.Key}"])}, so if it is empty nobody can set it");
        }
        if (segments.Count > 0)
        {
            retired.Add($"{Retired(segments)}, so an entry without one can't get it");
        }
        var set = own is { Retired: true }
            ? $"Publish the entry '{reference.Field}' points to with a '{reference.TargetField}'."
            : $"Set '{reference.Field}' to a published entry with a '{reference.TargetField}'.";
        return retired.Count == 0 ? set : $"{set} {string.Join(", and ", retired)}: {RetiredHint}";
    }

    private static string Retired(IEnumerable<string> keys)
    {
        var names = keys.Select(k => $"'{k}'").ToList();
        return $"{string.Join(" and ", names)} {(names.Count == 1 ? "is" : "are")} retired";
    }

    /// <summary>
    /// A page's path in a locale, from its values in <paramref name="valuesLocale"/> (the locale itself, or the live
    /// fallback a fallback route serves). For a fallback route a missing parent or mount means no route; for a canonical
    /// one it is a validation problem.
    /// </summary>
    internal static async ValueTask<RouteRow?> PathAsync(OperationContext ctx, FutureState state, LoadedEntry after, SiteDefinition site, string locale, string valuesLocale,
        bool fallback, CancellationToken ct)
    {
        var entry = after.Entry;
        var type = after.Type;
        var route = type.Route!;
        var slug = (string?)after.PublishedFieldValue(valuesLocale, "slug") ?? "";
        var prefix = site.PathPrefix(locale);
        RouteRow Make(string path) => new(site.Id, locale, path, entry.Id, RouteRow.Canonical, ctx.Now);

        if (route.IsTree)
        {
            if (after.CurrentParent is not { } parentId)
            {
                return Make(RoutePaths.TreePath(site, locale, null, slug));
            }
            var parentRoute = await state.CanonicalRouteAsync(site.Id, locale, parentId, ct).ConfigureAwait(false)
                ?? (fallback ? await state.FallbackRouteAsync(site.Id, locale, parentId, ct).ConfigureAwait(false) : null);
            if (parentRoute is null)
            {
                return fallback ? null : throw Fail.Validation(ValidationReason.ParentNotLive, "The entry can't be published",
                    $"The parent page '{parentId}' of '{entry.Id}' isn't published in '{locale}', so the page would have no URL there.",
                    "Publish the parent first (in this locale).",
                    [new ProblemError("/sys/parent", "parentNotLive", $"The parent page isn't published in '{locale}'") { Target = parentId, Locale = locale }],
                    new ProblemFix("entries.publish", new JsonObject { ["entry"] = parentId.ToString() }));
            }
            return Make(RoutePaths.TreePath(site, locale, parentRoute.Path, slug));
        }

        string? anchorPath = null;
        Guid? anchorEntry = null;
        if (route.Mount is { } mount)
        {
            var mounted = await state.MountAsync(site, locale, mount.SettingsType!, mount.Field!, ct).ConfigureAwait(false);
            if (mounted is null)
            {
                return fallback ? null : throw Fail.Validation(ValidationReason.MountNotLive, "The entry can't be published",
                    $"'{type.Key}' pages are mounted under the page '{mount.SettingsType}.{mount.Field}' points to in '{site.Id}', and in '{locale}' there is none " +
                    "(the setting is empty or not published, or its page isn't published in the locale).",
                    MountHint(ctx.Schema, mount),
                    [new ProblemError("/sys/url", "mountNotLive", $"No mount page in '{locale}'")]);
            }
            anchorPath = mounted.Value.Path;
        }
        else if (route.Reference is { } reference)
        {
            anchorEntry = RefId(after.PublishedFieldValue(valuesLocale, reference.Field!));
            anchorPath = anchorEntry is { } target ? await ReferencePrefixAsync(ctx, state, site, locale, route.AnchorKey!, target, ct).ConfigureAwait(false) : null;
            if (anchorPath is null)
            {
                return fallback ? null : throw Fail.Validation(ValidationReason.RequiredRefNotLive, "The entry can't be published",
                    $"The route of '{entry.Id}' takes '{reference.TargetField}' from the entry '{reference.Field}' points to, which has none in '{locale}'.",
                    ReferenceHint(ctx.Schema, type, reference),
                    [new ProblemError("/fields/" + reference.Field, "requiredRefNotLive", $"No '{reference.TargetField}' in '{locale}'")]);
            }
        }

        var rest = new List<string>();
        foreach (var token in route.AfterAnchor)
        {
            switch (token.Kind)
            {
                case RouteTokenKind.Literal:
                    rest.Add(token.Text!);
                    break;
                case RouteTokenKind.Slug:
                    rest.Add(slug);
                    break;
                case RouteTokenKind.Field:
                    var segment = Segment(type.FindField(token.Field!), after.PublishedFieldValue(valuesLocale, token.Field!), token.Format);
                    if (segment is null)
                    {
                        return fallback ? null : throw Fail.Validation(ValidationReason.RequiredMissing, "The entry can't be published",
                            $"The route of '{entry.Id}' takes a segment from '{token.Field}', which has no value that can be part of a path in '{valuesLocale}'.",
                            type.FindField(token.Field!) is { Retired: true }
                                ? $"'{token.Field}' is retired, so nobody can set it: {RetiredHint}"
                                : $"Set '{token.Field}'.",
                            [new ProblemError("/fields/" + token.Field, "requiredMissing", "Needed for the URL")]);
                    }
                    rest.Add(segment);
                    break;
            }
        }
        var restPath = string.Join('/', rest);
        if (anchorPath is null)
        {
            return Make((prefix.Length == 0 ? "" : prefix) + "/" + restPath);
        }
        return Make(RouteRow.Join(anchorPath, restPath)) with { AnchorKey = route.AnchorKey, AnchorEntryId = anchorEntry, AnchorPath = anchorPath };
    }

    /// <summary>A reference prefix's path in a locale: the site prefix, the literals before the segment, and the referenced entry's field.</summary>
    public static async ValueTask<string?> ReferencePrefixAsync(OperationContext ctx, FutureState state, SiteDefinition site, string locale, string key, Guid target,
        CancellationToken ct)
    {
        var type = ctx.Schema.Types.FirstOrDefault(t => t.Route?.AnchorKey == key);
        if (type?.Route?.Reference is not { } reference)
        {
            return null;
        }
        var value = await state.PublishedValueAsync(target, site, locale, reference.TargetField!, ct).ConfigureAwait(false);
        var targetType = state.Entries.TryGetValue(target, out var after) ? after.Type
            : state.TargetType(target) is { } targetKey ? ctx.Schema.FindType(targetKey) : null;
        if (ReferenceSegment(ReferenceField(ctx, type, reference, targetType), value) is not { } segment)
        {
            return null;
        }
        var parts = type.Route.BeforeAnchor.Select(t => t.Text!).Append(segment);
        return site.PathPrefix(locale) + "/" + string.Join('/', parts);
    }

    /// <summary>The referenced entry's field a reference segment takes its path segment from (a slug or text field).</summary>
    internal static FieldSchema? ReferenceField(OperationContext ctx, ContentTypeSchema type, RouteToken reference, ContentTypeSchema? targetType = null)
    {
        if (targetType?.FindField(reference.TargetField!) is { } known)
        {
            return known;
        }
        foreach (var key in type.FindField(reference.Field!)?.Targets ?? [])
        {
            if (ctx.Schema.FindType(key)?.FindField(reference.TargetField!) is { } field)
            {
                return field;
            }
        }
        return null;
    }

    /// <summary>A referenced entry's segment in a prefix: its slug as it is, a text field made into one.</summary>
    internal static string? ReferenceSegment(FieldSchema? field, JsonNode? value) => field is null
        ? Slugify(value is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null)
        : Segment(field, value, null);

    /// <summary>
    /// The fields of its own a page's address is built from and that give it no segment yet, in the pattern's order. A tree page without a
    /// parent is its site's root, which needs no slug.
    /// </summary>
    public static IReadOnlyList<string> MissingFields(ContentTypeSchema type, Guid? parent, JsonObject values)
    {
        var missing = new List<string>();
        foreach (var token in type.Route?.Tokens ?? [])
        {
            var key = token.Kind switch
            {
                RouteTokenKind.Slug when !(type.Route!.IsTree && parent is null) => "slug",
                RouteTokenKind.Field or RouteTokenKind.Reference => token.Field!,
                _ => null,
            };
            if (key is null || missing.Contains(key))
            {
                continue;
            }
            var has = token.Kind == RouteTokenKind.Reference ? RefId(values[key]) is not null : Segment(type.FindField(key), values[key], token.Format) is not null;
            if (!has)
            {
                missing.Add(key);
            }
        }
        return missing;
    }

    /// <summary>A field value as path segments: a date in its format, a number, an enum member, a slug, or text made into a slug.</summary>
    public static string? Segment(FieldSchema? field, JsonNode? value, string? format)
    {
        if (field is null || value is not JsonValue v)
        {
            return null;
        }
        switch (field.Kind)
        {
            case FieldKind.Date when format is not null && DateOnly.TryParseExact(v.GetValue<string>(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date):
                return format.Replace("yyyy", date.Year.ToString("D4", CultureInfo.InvariantCulture), StringComparison.Ordinal)
                    .Replace("MM", date.Month.ToString("D2", CultureInfo.InvariantCulture), StringComparison.Ordinal)
                    .Replace("dd", date.Day.ToString("D2", CultureInfo.InvariantCulture), StringComparison.Ordinal);
            case FieldKind.Number:
                return v.ToJsonString();
            case FieldKind.Enum or FieldKind.Slug:
                return v.GetValue<string>() is { Length: > 0 } key ? key : null;
            case FieldKind.Text:
                return Slugify(v.GetValue<string>());
            default:
                return null;
        }
    }

    /// <summary>
    /// Text as a path segment: lowercase letters and digits, with the letters NFKD doesn't split written out (<c>æ</c>
    /// as <c>ae</c>, <c>ø</c> as <c>o</c>, <c>ß</c> as <c>ss</c>, <c>đ</c> as <c>d</c>, <c>ł</c> as <c>l</c>,
    /// <c>œ</c> as <c>oe</c>, <c>þ</c> as <c>th</c>, <c>ð</c> as <c>d</c>), everything else a single hyphen.
    /// </summary>
    public static string? Slugify(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }
        var result = new StringBuilder();
        foreach (var c in text.Normalize(NormalizationForm.FormKD).ToLowerInvariant())
        {
            if (WrittenOut(c) is { } written)
            {
                result.Append(written);
            }
            else if (c is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                result.Append(c);
            }
            else if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark && result.Length > 0 && result[^1] != '-')
            {
                result.Append('-');
            }
        }
        var slug = result.ToString().Trim('-');
        return slug.Length == 0 ? null : slug;
    }

    /// <summary>The letters NFKD leaves whole, written out as letters a slug holds.</summary>
    private static string? WrittenOut(char c) => c switch
    {
        'æ' => "ae",
        'ø' => "o",
        'ß' => "ss",
        'đ' => "d",
        'ł' => "l",
        'œ' => "oe",
        'þ' => "th",
        'ð' => "d",
        _ => null,
    };

    /// <summary>
    /// Refuses a planned route at an address of the CMS or the front end (docs/spec/03-content-model.md#reserved-addresses-m19).
    /// A page that was there before the address was reserved stays: taking down another of its locales doesn't meet the
    /// rule, but publishing it there again does. Where a schema plan moved the page's prefix, it was where it was before the
    /// plan (<see cref="EntryPlan.EarlierPaths"/>): the stored route already has the new prefix. A fallback route is compared
    /// the same way, as a plan that recomputes routes publishes no part and moves no page.
    /// </summary>
    private static async ValueTask CheckReservedAsync(OperationContext ctx, FutureState state, EntryOutcome outcome, CancellationToken ct)
    {
        var entry = outcome.After.Entry.Id;
        foreach (var route in outcome.Routes)
        {
            await EnsureLengthAsync(state, route, entry, outcome.After.Type.IsTreePage && outcome.After.CurrentParent is null ? "/sys/url" : "/fields/slug", ct).ConfigureAwait(false);
            if (ReservedAddresses.Check(ctx, route, entry, outcome.After.Type.IsTreePage && outcome.After.CurrentParent is null ? "/sys/url" : "/fields/slug") is not { } refusal)
            {
                continue;
            }
            if (outcome.Published.Any(p => p.After.IsInvariant || p.After.Locale == route.Locale || route.Kind == RouteRow.Fallback) ||
                (route.Kind == RouteRow.Fallback && outcome.Plan.Move is not null) ||
                await WasAtAsync(state, outcome.Plan, route, entry, ct).ConfigureAwait(false) != route.Path)
            {
                throw new ProblemException(refusal.Problem) { ReservedRoute = (route.Locale, route.Kind) };
            }
        }
    }

    /// <summary>
    /// Where a page was before this publish in a site's locale: before a schema plan moved its prefix, else its stored route.
    /// A fallback route that had none before falls back to where the page's canonical route was in that locale, as taking
    /// down the locale moves it to a fallback at the address it already had.
    /// </summary>
    private static async ValueTask<string?> WasAtAsync(FutureState state, EntryPlan plan, RouteRow route, Guid entry, CancellationToken ct)
    {
        if (route.Kind == RouteRow.Fallback)
        {
            if (plan.EarlierFallbackPaths is { } earlierFallback && earlierFallback.TryGetValue((route.SiteId, route.Locale), out var wasFallback))
            {
                return wasFallback;
            }
            if ((await state.StoredFallbackRouteAsync(route.SiteId, route.Locale, entry, ct).ConfigureAwait(false)) is { } storedFallback)
            {
                return storedFallback.Path;
            }
        }
        if (plan.EarlierPaths is { } earlier && earlier.TryGetValue((route.SiteId, route.Locale), out var was))
        {
            return was.Path;
        }
        return (await state.StoredCanonicalRouteAsync(route.SiteId, route.Locale, entry, ct).ConfigureAwait(false))?.Path;
    }

    /// <summary>Refuses a planned canonical route whose full path another entry will hold.</summary>
    private static async ValueTask CheckTakenAsync(FutureState state, EntryOutcome outcome, CancellationToken ct)
    {
        var after = outcome.After;
        foreach (var route in outcome.Routes.Where(r => r.Kind == RouteRow.Canonical))
        {
            if (await state.RouteHolderAsync(route.SiteId, route.Locale, route.Path, after.Entry.Id, ct).ConfigureAwait(false) is { } holder)
            {
                var root = after.Type.IsTreePage && after.CurrentParent is null;
                throw RouteTaken(route, holder, after.Entry.Id,
                    root ? $"The site '{route.SiteId}' already has a root page at '{route.Path}' (entry '{holder}')."
                        : $"The path '{route.Path}' in '{route.SiteId}' ({route.Locale}) already belongs to entry '{holder}'.",
                    root ? "Give this page a parent." : "Change the slug, or move the page.",
                    root ? "/sys/parent" : "/fields/slug");
            }
        }
    }

    internal static ProblemException RouteTaken(RouteRow route, Guid holder, Guid entry, string detail, string hint, string pointer) =>
        InSite(route.SiteId, Fail.Conflict(ConflictReason.RouteTaken, detail, hint,
            [new ProblemError(pointer, "routeTaken", $"'{route.Path}' is taken")],
            new JsonObject
            {
                ["path"] = route.Path,
                ["site"] = route.SiteId,
                ["locale"] = route.Locale,
                ["entry"] = entry.ToString(),
                ["conflictingEntry"] = holder.ToString(),
            }));

    /// <summary>Refuses a route whose path is longer than one may be and than the one the page had (<see cref="RoutePaths.IsTooLong(string, string)"/>).</summary>
    private static async ValueTask EnsureLengthAsync(FutureState state, RouteRow route, Guid entry, string pointer, CancellationToken ct)
    {
        if (!state.Reroutes && RoutePaths.IsTooLong(route.Path) && RoutePaths.IsTooLong(route.Path, await state.WasPathAsync(route, ct).ConfigureAwait(false)))
        {
            throw PathTooLong(route.SiteId, route.Locale, $"The change puts entry '{entry}' at", entry, pointer);
        }
    }

    private static ProblemException PathTooLong(string site, string locale, string cause, Guid? entry, string pointer) =>
        InSite(site, new ProblemException(Fail.Validation(ValidationReason.PathTooLong, "The path is too long",
            $"{cause} a path of more than {RoutePaths.MaxBytes} bytes in '{site}' ({locale}).",
            "Give the page, or one above it, a shorter slug, or move it up.",
            [new ProblemError(pointer, "pathTooLong", $"A path has at most {RoutePaths.MaxBytes} bytes")]).Problem) { Entry = entry });

    /// <summary>The refusal of a change to <paramref name="entry"/> that puts <paramref name="page"/> (itself, or one below it) too deep in its tree; <c>null</c> for one that isn't there yet.</summary>
    internal static ProblemException TooDeep(Guid? entry, Guid? page, string pointer = "/sys/parent") =>
        new(Fail.Validation(ValidationReason.TreeTooDeep, "The page is too deep in its tree",
            $"{(page is { } id ? $"The entry '{id}'" : page == entry ? "The page" : "A page below it")} would be more than {RoutePaths.MaxDepth} levels below its site's root page.",
            "Put the page further up.",
            [new ProblemError(pointer, "treeTooDeep", $"A change can put a page at most {RoutePaths.MaxDepth} levels below the root")]).Problem) { Entry = entry };

    /// <summary>A problem about an address in a site (<see cref="Problem.EntrySite"/>), whichever entry it is about.</summary>
    internal static ProblemException InSite(string site, ProblemException ex) => new(ex.Problem with { EntrySite = site }) { Entry = ex.Entry };

    /// <summary>
    /// The routes a publish moves without planning them: the stored descendants of a tree page whose path changes, and the
    /// routes below an anchor whose path changes (one row, but their full paths still mustn't collide, <see cref="AnchorCollisions"/>).
    /// The descendants that earlier changes move (<see cref="FutureState.Sections"/>) aren't read again: what this one moves is
    /// looked up among them. A mount that disappears while routes below it stay live is refused.
    /// </summary>
    /// <param name="followed">The pages of earlier changes that this one moves (<see cref="FollowRoutesAsync"/>), whose descendants go along.</param>
    private static async ValueTask CheckMovesAsync(OperationContext ctx, FutureState state, IReadOnlyList<EntryOutcome> outcomes,
        IReadOnlyList<(Guid Entry, IReadOnlyList<RouteRow> Moved)> followed, CancellationToken ct)
    {
        var earlier = state.Sections.ToList();
        // Subtrees: each stored descendant's new path, read for the whole subtree in one query.
        var claimed = new Dictionary<(string, string, string), Guid>();
        var subtrees = new List<AnchorCollisions.Subtree>();
        var trees = outcomes.Where(o => o.After.Type.IsTreePage && o.After.Entry.SiteId is not null)
            .Select(o => (o.After.Entry, Routes: (IEnumerable<RouteRow>)o.Routes))
            .Concat(followed.Select(f => (state.Get(f.Entry)!.Entry, Routes: (IEnumerable<RouteRow>)f.Moved)).Where(f => state.Get(f.Entry.Id)!.Type.IsTreePage));
        // Which pages move, then their descendants all in one round trip, then the checks page by page.
        var moving = new List<(EntryRow Entry, RouteRow Planned, RouteRow Stored, string? Was)>();
        foreach (var (entry, routes) in trees)
        {
            foreach (var planned in routes.Where(r => r.Kind == RouteRow.Canonical))
            {
                var stored = await state.StoredCanonicalRouteAsync(planned.SiteId, planned.Locale, entry.Id, ct).ConfigureAwait(false);
                // Where the page was already, so are the pages below it: those an earlier change moved there were checked with it, and stay in Sections.
                var was = stored is null ? null : await state.WasAtAsync(stored, ct).ConfigureAwait(false);
                if (stored is not null && was != planned.Path)
                {
                    moving.Add((entry, planned, stored, was));
                }
            }
        }
        var found = moving.Count == 0 ? [] : await ctx.Content.GetMovedDescendantsAsync(
            [.. moving.Select(m => new SubtreeMove(m.Entry.Id, m.Planned.SiteId, m.Planned.Locale, m.Stored.Path, m.Planned.Path))], ct).ConfigureAwait(false);
        foreach (var ((entry, planned, stored, was), descendants) in moving.Zip(found))
        {
            var pages = new List<(Guid Entry, string Path)>();
            // The pages below it go as much deeper as it does, and their paths become as much longer as its own: only then can that be refused.
            var depth = await state.DepthAsync(entry.Id, [], ct).ConfigureAwait(false);
            var deeper = !state.Reroutes && !(depth <= await state.WasDepthAsync(state.Get(entry.Id)!, ct).ConfigureAwait(false));
            var longer = !state.Reroutes && (was is null || Encoding.UTF8.GetByteCount(planned.Path) > Encoding.UTF8.GetByteCount(was));
            foreach (var descendant in descendants)
            {
                if (state.Entries.ContainsKey(descendant.EntryId) || MovesWithNearerAncestor(state, descendant, entry.Id))
                {
                    continue;
                }
                var moved = new RouteRow(planned.SiteId, planned.Locale, descendant.NewPath, descendant.EntryId, RouteRow.Canonical, ctx.Now);
                if (deeper && depth + LevelsBelow(descendant, entry.Id) > RoutePaths.MaxDepth)
                {
                    throw TooDeep(entry.Id, descendant.EntryId);
                }
                if (longer && RoutePaths.IsTooLong(moved.Path))
                {
                    throw PathTooLong(moved.SiteId, moved.Locale, $"Moving '{entry.Id}' moves its descendant '{descendant.EntryId}' to", entry.Id, "/sys/url");
                }
                if (ReservedAddresses.Check(ctx, moved, descendant.EntryId, "/sys/url", $"Moving '{entry.Id}' moves its descendant '{descendant.EntryId}' to") is { } reserved)
                {
                    throw new ProblemException(reserved.Problem) { Entry = entry.Id };
                }
                Guid? holder = null;
                if (descendant.Holder is { } stays && !state.Entries.ContainsKey(stays) && state.PlannedRoutes(stays) is null &&
                    (await state.CanonicalRouteAsync(moved.SiteId, moved.Locale, stays, ct).ConfigureAwait(false))?.Path == moved.Path)
                {
                    holder = stays;
                }
                holder ??= state.PlannedHolder(moved.SiteId, moved.Locale, moved.Path, descendant.EntryId);
                if (holder is null && claimed.TryGetValue((moved.SiteId, moved.Locale, moved.Path), out var other))
                {
                    holder = other;
                }
                if (holder is { } taken)
                {
                    throw RouteTaken(moved, taken, descendant.EntryId,
                        $"Moving '{entry.Id}' moves its descendant '{descendant.EntryId}' to '{moved.Path}' in '{moved.SiteId}' ({moved.Locale}), which belongs to entry '{taken}'.",
                        "Change one of the slugs, or move the pages apart.", "/sys/url");
                }
                claimed[(moved.SiteId, moved.Locale, moved.Path)] = descendant.EntryId;
                pages.Add((descendant.EntryId, moved.Path));
            }
            if (pages.Count > 0)
            {
                subtrees.Add(new AnchorCollisions.Subtree(planned.SiteId, planned.Locale, entry.Id, stored.Path, planned.Path, pages));
                if (stored.Path != planned.Path)
                {
                    state.AddSection(new FutureState.MovedSection(planned.SiteId, planned.Locale, entry.Id, stored.Path, planned.Path));
                }
            }
        }

        // Mounts: recomputed when the publish changes a tree page or a singleton of the site. Those that only an earlier scheduled
        // changeset in the state moves were checked with it, but what this one publishes can meet them.
        var anchors = new AnchorCollisions();
        var changed = Sites(outcomes.Select(o => o.After)).ToHashSet(StringComparer.Ordinal);
        static IEnumerable<string> Sites(IEnumerable<LoadedEntry> entries) =>
            entries.Where(e => e.Entry.SiteId is not null && (e.Type.IsTreePage || e.Type.IsSingleton)).Select(e => e.Entry.SiteId!).Distinct(StringComparer.Ordinal);
        foreach (var site in Sites(state.Entries.Values).Select(ctx.Schema.FindSite).OfType<SiteDefinition>())
        {
            foreach (var anchor in (await state.StoredAnchorsAsync(site.Id, ct).ConfigureAwait(false)).Where(a => a.Kind == RouteRow.Mount))
            {
                if (!RouteSchema.TryParseMountKey(anchor.AnchorKey!, out var settingsType, out var field))
                {
                    continue;
                }
                var future = await state.MountAsync(site, anchor.Locale, settingsType, field, ct).ConfigureAwait(false);
                var returns = state.AnchorReturns(anchor, future?.Path);
                anchors.Add(anchor, future?.Path, returns);
                if (!changed.Contains(site.Id))
                {
                    continue;
                }
                if (future is null)
                {
                    var below = (await ctx.Content.GetAnchoredEntriesAsync(site.Id, anchor.Locale, anchor.AnchorKey!, null, 6, ct).ConfigureAwait(false))
                        .Where(id => !state.Entries.ContainsKey(id))
                        .ToList();
                    if (below.Count > 0)
                    {
                        throw InSite(site.Id, Fail.Validation(ValidationReason.MountInUse, "The change would unmount live pages",
                            $"Published pages are mounted under '{anchor.Path}' ({settingsType}.{field}) in '{site.Id}' ({anchor.Locale}): {string.Join(", ", below)}" +
                            (below.Count > 5 ? " and more" : "") + ". Without the mount page they would have no URL.",
                            $"Point '{settingsType}.{field}' to another published page instead, or unpublish those pages first.",
                            [.. below.Select((id, i) => new ProblemError($"/mounted/{i}", "mountInUse", $"Entry '{id}' is mounted there"))]));
                    }
                    continue;
                }
                if (future.Value.Path != anchor.Path || returns)
                {
                    await CheckAnchorMoveAsync(ctx, state, anchor, future.Value.Path, earlier, ct).ConfigureAwait(false);
                    foreach (var cause in outcomes.Where(o => o.After.Entry.SiteId == site.Id && (o.After.Type.IsTreePage || o.After.Type.IsSingleton)))
                    {
                        cause.AddMovedAnchor(anchor);
                    }
                }
            }
        }

        // Reference prefixes keyed by an entry the publish changes (a category's slug).
        var claims = new List<(string Site, string Locale, string Key, string Path, Guid Anchor, Guid Claimant, string Pointer)>();
        var prefixesOf = await state.StoredPrefixesAsync(ct).ConfigureAwait(false);
        var moves = new Dictionary<Guid, (string? Path, bool Returns)>();
        // Where the state has every prefix of an entry it changes or that its pages hang off.
        var prefixes = new Dictionary<(string Site, string Locale, string Key, Guid Anchor), string?>();
        foreach (var anchor in state.Entries.Keys.SelectMany(id => prefixesOf[id]))
        {
            var future = await state.AnchorPathAsync(anchor.SiteId, anchor.Locale, anchor.AnchorKey!, anchor.AnchorEntryId, anchor.Path, ct).ConfigureAwait(false);
            moves[anchor.Id!.Value] = (future, state.AnchorReturns(anchor, future));
            anchors.Add(anchor, future, moves[anchor.Id!.Value].Returns);
            prefixes[(anchor.SiteId, anchor.Locale, anchor.AnchorKey!, anchor.AnchorEntryId!.Value)] = future;
        }
        foreach (var outcome in outcomes)
        {
            foreach (var anchor in prefixesOf[outcome.After.Entry.Id])
            {
                if (moves[anchor.Id!.Value] is ({ } future, var returns) && (future != anchor.Path || returns))
                {
                    await CheckAnchorMoveAsync(ctx, state, anchor, future, earlier, ct).ConfigureAwait(false);
                    outcome.AddMovedAnchor(anchor);
                    claims.Add((anchor.SiteId, anchor.Locale, anchor.AnchorKey!, future, anchor.AnchorEntryId!.Value, outcome.After.Entry.Id, "/fields/" + ReferenceTargetField(ctx, anchor.AnchorKey!)));
                }
            }
        }

        // Reference prefixes the publish's pages hang off, those only a fallback route does too: its anchor is stored as well.
        foreach (var outcome in outcomes)
        {
            foreach (var route in outcome.Routes.Where(r => r.AnchorEntryId is not null && r.AnchorPath is not null))
            {
                claims.Add((route.SiteId, route.Locale, route.AnchorKey!, route.AnchorPath!, route.AnchorEntryId!.Value, outcome.After.Entry.Id,
                    "/fields/" + (outcome.After.Type.Route?.Reference?.Field ?? "slug")));
            }
        }

        // Those only the state's pages have aren't stored yet: one that an earlier change's page brings moves with its entry too.
        var changes = outcomes.Select(o => o.After.Entry.Id).ToHashSet();
        foreach (var route in state.AllPlannedRoutes.Where(r => r.AnchorEntryId is not null && r.AnchorPath is not null))
        {
            var id = (route.SiteId, route.Locale, Key: route.AnchorKey!, Anchor: route.AnchorEntryId!.Value);
            if (prefixes.ContainsKey(id))
            {
                continue;
            }
            prefixes[id] = await state.AnchorPathAsync(route.SiteId, route.Locale, route.AnchorKey!, route.AnchorEntryId, route.AnchorPath, ct).ConfigureAwait(false);
            if (prefixes[id] is { } path && changes.Contains(id.Anchor))
            {
                claims.Add((id.SiteId, id.Locale, id.Key, path, id.Anchor, id.Anchor, "/fields/" + ReferenceTargetField(ctx, id.Key)));
            }
        }
        foreach (var (id, path) in prefixes)
        {
            state.SetPrefix(id.Site, id.Locale, id.Key, id.Anchor, path);
        }
        await CheckAnchorClaimsAsync(state, claims, prefixes, ct).ConfigureAwait(false);
        await anchors.CheckAsync(state, subtrees, ct).ConfigureAwait(false);
    }

    /// <summary>How many levels a stored descendant is below a page: its tree path is the ids above it and its own.</summary>
    private static int LevelsBelow(MovedDescendant descendant, Guid page)
    {
        var ids = descendant.TreePath.Split('/');
        return ids.Length - 1 - Array.IndexOf(ids, page.ToString());
    }

    /// <summary>Whether a stored descendant's path is decided by an ancestor nearer than <paramref name="movedEntry"/> that the publish also routes.</summary>
    private static bool MovesWithNearerAncestor(FutureState state, MovedDescendant descendant, Guid movedEntry)
    {
        var ids = descendant.TreePath.Split('/');
        var start = Array.IndexOf(ids, movedEntry.ToString());
        for (var i = start + 1; i < ids.Length - 1; i++)
        {
            if (Guid.TryParse(ids[i], out var ancestor) && state.PlannedRoutes(ancestor) is not null)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>The field of the referenced entry a reference prefix's segment comes from (a category's <c>slug</c>).</summary>
    private static string ReferenceTargetField(OperationContext ctx, string key) =>
        ctx.Schema.Types.FirstOrDefault(t => t.Route?.AnchorKey == key)?.Route?.Reference?.TargetField ?? "slug";

    /// <summary>
    /// Refuses two reference prefixes of one key on one path: two categories with the same slug would put their products
    /// on the same URLs. A claim is a prefix the publish moves an anchor to, or one a planned route hangs off; it collides
    /// with another prefix the state has there, whether this publish or an earlier change brings it, or with a stored anchor of an
    /// entry the state doesn't change. A prefix goes with its last page (<see cref="SyncAnchorsAsync"/>), so one the state leaves
    /// nothing below, though it is still stored, collides with none; one with pages below whose entry makes no path any more is
    /// where it was (<see cref="FutureState.AnchorPathAsync"/>).
    /// </summary>
    /// <param name="prefixes">Where the state has the prefixes of the entries it changes and of its planned pages, those of the claims among them.</param>
    private static async ValueTask CheckAnchorClaimsAsync(FutureState state, List<(string Site, string Locale, string Key, string Path, Guid Anchor, Guid Claimant, string Pointer)> claims,
        Dictionary<(string Site, string Locale, string Key, Guid Anchor), string?> prefixes, CancellationToken ct)
    {
        if (claims.Count == 0)
        {
            return;
        }
        var at = prefixes.Where(p => p.Value is not null).ToLookup(p => (p.Key.Site, p.Key.Locale, p.Key.Key, p.Value!), p => p.Key.Anchor);
        foreach (var claim in claims.DistinctBy(c => (c.Site, c.Locale, c.Key, c.Path, c.Anchor)))
        {
            var stored = await state.Context.Content.FindAnchorsAtAsync(claim.Site, claim.Locale, claim.Key, claim.Path, ct).ConfigureAwait(false);
            var holders = at[(claim.Site, claim.Locale, claim.Key, claim.Path)]
                .Concat(stored.Select(a => a.AnchorEntryId).OfType<Guid>().Where(a => !state.Entries.ContainsKey(a)))
                .Where(a => a != claim.Anchor).Distinct();
            foreach (var holder in holders)
            {
                if (await state.HasPagesBelowAsync(claim.Site, claim.Locale, claim.Key, holder, ct).ConfigureAwait(false) &&
                    await state.HasPagesBelowAsync(claim.Site, claim.Locale, claim.Key, claim.Anchor, ct).ConfigureAwait(false))
                {
                    throw AnchorTaken(claim, holder);
                }
            }
        }
    }

    private static ProblemException AnchorTaken((string Site, string Locale, string Key, string Path, Guid Anchor, Guid Claimant, string Pointer) claim, Guid holder) =>
        RouteTaken(new RouteRow(claim.Site, claim.Locale, claim.Path, claim.Claimant, RouteRow.Anchor, DateTimeOffset.MinValue), holder, claim.Claimant,
            $"'{claim.Path}' in '{claim.Site}' ({claim.Locale}) is already the prefix of the pages below entry '{holder}', so entry '{claim.Anchor}' can't use it too: their pages would share URLs.",
            "Give one of them another slug.", claim.Pointer);

    /// <summary>
    /// Refuses an anchor move that would put a route below it on a full path a tree page keeps, or at an address of the CMS:
    /// every one when the anchor itself moves to such an address, and when it moves to the root the ones whose own first
    /// segment is. A tree page can keep its path or have it from one of the sections moved <paramref name="earlier"/>.
    /// </summary>
    private static async ValueTask CheckAnchorMoveAsync(OperationContext ctx, FutureState state, RouteRow anchor, string newPath,
        IReadOnlyList<FutureState.MovedSection> earlier, CancellationToken ct)
    {
        if (anchor.Id is { } movedAnchor && (newPath == "/" || ReservedAddresses.Check(ctx, anchor with { Path = newPath }, Guid.Empty, "") is not null))
        {
            var anchoredBelow = await ctx.Content.FindAnchoredUnderAsync(movedAnchor, newPath == "/" ? ReservedAddresses.Segments(ctx, anchor.SiteId, anchor.Locale) : null, ct)
                .ConfigureAwait(false);
            foreach (var (anchored, rest) in anchoredBelow.Where(b => !state.Entries.ContainsKey(b.Entry)))
            {
                var route = new RouteRow(anchor.SiteId, anchor.Locale, RouteRow.Join(newPath, rest), anchored, RouteRow.Canonical, ctx.Now);
                if (ReservedAddresses.Check(ctx, route, anchored, "/sys/url", $"Moving '{anchor.Path}' to '{newPath}' moves entry '{anchored}' to") is { } reserved)
                {
                    throw reserved;
                }
            }
        }
        // The rest of a page's path stays as it is, so only a longer anchor can make one too long.
        var room = RoutePaths.MaxBytes - Encoding.UTF8.GetByteCount(newPath) - (newPath == "/" ? 0 : 1);
        if (!state.Reroutes && Encoding.UTF8.GetByteCount(newPath) > Encoding.UTF8.GetByteCount(anchor.Path) && anchor.Id is { } longer &&
            await ctx.Content.FindLongAnchoredAsync(longer, room, [.. state.Entries.Keys], ct).ConfigureAwait(false) is { } tooLong)
        {
            throw PathTooLong(anchor.SiteId, anchor.Locale, $"Moving '{anchor.Path}' moves entry '{tooLong}' to", null, "/sys/url");
        }
        await CheckAsync(newPath, "", path => path).ConfigureAwait(false);
        foreach (var section in earlier.Where(s => s.SiteId == anchor.SiteId && s.Locale == anchor.Locale))
        {
            if (section.To == newPath || Below(section.To, newPath))
            {
                // The anchor comes to the section's path or below it: everything below the anchor is where the section's pages are. Those
                // that were in one place before move together and stay as they were.
                var stored = section.StoredAt(newPath);
                if (stored != anchor.Path)
                {
                    await CheckAsync(stored, "", section.MovedTo).ConfigureAwait(false);
                }
            }
            else if (Below(newPath, section.To))
            {
                // Above it: only the pages below the anchor whose rest leads there.
                var rest = RouteRow.RelativeTo(newPath, section.To);
                if (RouteRow.Join(anchor.Path, rest) != section.From)
                {
                    await CheckAsync(section.From, rest + "/", section.MovedTo).ConfigureAwait(false);
                }
            }
        }

        // Pages that meet only in passing, as the publish moves one of them away, are read over.
        async ValueTask CheckAsync(string storedAt, string below, Func<string, string> moved)
        {
            for (var limit = 20; ; limit *= 10)
            {
                var meeting = await ctx.Content.FindAnchorCollisionsAsync(anchor.SiteId, anchor.Locale, anchor.AnchorKey!, anchor.AnchorEntryId, storedAt, below, limit, ct).ConfigureAwait(false);
                foreach (var (tree, anchored, stored) in meeting)
                {
                    var path = moved(stored);
                    if (!state.Entries.ContainsKey(anchored) && !state.Entries.ContainsKey(tree) &&
                        (await state.CanonicalRouteAsync(anchor.SiteId, anchor.Locale, tree, ct).ConfigureAwait(false))?.Path == path)
                    {
                        throw AnchorCollisions.Taken(anchor, newPath, path, anchored, tree);
                    }
                }
                if (meeting.Count < limit)
                {
                    return;
                }
            }
        }

        static bool Below(string upper, string lower) => lower != upper && lower.StartsWith(upper == "/" ? upper : upper + "/", StringComparison.Ordinal);
    }

    // Manual redirects

    /// <summary>
    /// The redirect route a published manual redirect entry declares: its from-path (or prefix, with <c>/*</c>) in its
    /// site, to its target's current URL (or an external URL). Refused when a live page holds the path, a query or fragment
    /// is in the from-path, or it would loop. Only the redirect's own site's redirects take part in collisions and loops.
    /// </summary>
    private static async ValueTask<IReadOnlyList<RouteRow>> PlanRedirectAsync(OperationContext ctx, FutureState state, LoadedEntry after, bool publishing, CancellationToken ct)
    {
        var entry = after.Entry;
        if (state.LiveKeys(after).Count == 0 || entry.SiteId is not { } siteId || ctx.Schema.FindSite(siteId) is not { } site)
        {
            state.SetRedirects(entry.Id, []);
            return [];
        }
        var values = after.Type.Upgrade(Publishing.PublishedValues(after, site.DefaultLocale));
        var source = ReadRedirectSource(site, values);
        var from = source.From;
        var prefix = source.Prefix;
        var path = source.Path;
        if (path is null)
        {
            throw Invalid("/fields/from", $"'from' is '{from}'; it must be a path such as '/old-page' (or '/old-blog/*' for everything under a prefix).");
        }
        if (publishing && RedirectFromQueryOrFragment(from) is { } queryOrFragment)
        {
            throw Invalid("/fields/from", queryOrFragment);
        }
        if (RedirectRules.StatusProblem(values) is { } statusProblem)
        {
            throw RedirectRuleProblem(statusProblem);
        }
        if (publishing && RedirectRules.TargetProblem(values) is { } targetProblem)
        {
            throw RedirectRuleProblem(targetProblem);
        }
        var status = RedirectRules.Status(values);
        if (source.Problem is { } localeProblem)
        {
            throw localeProblem;
        }
        var locale = source.Locale!;
        var row = new RouteRow(site.Id, locale, path, entry.Id, prefix ? RouteRow.PrefixRedirect : RouteRow.Redirect, ctx.Now)
        {
            Status = status,
            SourceEntryId = entry.Id,
        };
        if (ReservedAddresses.Check(ctx, row, entry.Id, "/fields/from", $"The redirect '{entry.Id}' would be from") is { } reserved)
        {
            throw reserved;
        }

        string? target = null;
        if (status == RedirectRules.Gone)
        {
            // 410 Gone: the route answers that the path is gone for good, with no target and no chain to follow.
        }
        else if (values["to"] is JsonObject link && (string?)link["kind"] == "internal" && RefId(link["ref"]) is { } targetId)
        {
            target = (await state.CanonicalRouteAsync(site.Id, locale, targetId, ct).ConfigureAwait(false)
                ?? await FirstLiveRouteAsync(state, site, locale, targetId, ct).ConfigureAwait(false))?.Path;
            if (target is null)
            {
                throw Invalid("/fields/to", $"The redirect's target '{targetId}' has no URL in '{site.Id}'.");
            }
            row = row with { EntryId = targetId };
        }
        else
        {
            target = RouteRow.CleanLocation((string?)(values["to"] as JsonObject)?["href"]);
            if (publishing && prefix && target is not null && !target.StartsWith('/') && !target.StartsWith('\\') && !Uri.CheckSchemeName(target[..Math.Max(0, target.IndexOf(':'))]))
            {
                // It would lead somewhere else from each depth below the prefix, and back below it from most.
                throw Invalid("/fields/to", $"'to' is '{target}'; a redirect from everything below a path leads to a path that starts with '/' or to a full URL.");
            }
            row = row with { Location = target };
        }

        if (await state.ManualRedirectAsync(site.Id, locale, path, prefix, entry.Id, ct).ConfigureAwait(false) is { SourceEntryId: { } duplicate })
        {
            throw Fail.Conflict(ConflictReason.RouteTaken, $"The redirect '{duplicate}' already redirects '{from}' in '{site.Id}'; two redirects from one path would leave it to chance which applies.",
                "Change that redirect instead, or unpublish it first.", [new ProblemError("/fields/from", "routeTaken", $"'{from}' is already redirected")],
                new JsonObject { ["path"] = path, ["site"] = site.Id, ["locale"] = locale, ["entry"] = entry.Id.ToString(), ["conflictingEntry"] = duplicate.ToString() });
        }

        if (!prefix && await state.RouteHolderAsync(site.Id, locale, path, Guid.Empty, ct).ConfigureAwait(false) is { } holder)
        {
            throw RedirectFromPage(path, holder);
        }

        // A loop: the redirect leads to the redirected path (or below a redirected prefix), directly or through other manual redirects, which
        // are followed as they are served. One from a prefix is followed from a path below it that nothing else is from.
        // Checked when the redirect is published: one that is live already keeps its route. Browsers give up after about 20.
        // A 410 is where the chain ends, not a step in it.
        var at = status == RedirectRules.Gone
            ? null
            : Led(row, row.Location ?? Written(target), RequestedPath.OfServer(prefix ? RouteRow.Join(path, "*") : path, null));
        for (var hops = 0; publishing && hops < 20 && at?.Normalized is { } next; hops++)
        {
            if (Reaches(next, path, prefix))
            {
                throw Loop();
            }
            // A relative target stays on the redirect's host: in its locale when paths don't name one.
            var hopLocale = site.PathsNameLocale ? site.LocaleOfPath(next) : locale;
            var hop = await state.ManualRedirectAsync(site.Id, hopLocale, next, prefix: false, entry.Id, ct).ConfigureAwait(false);
            if (hop is null)
            {
                // The longest prefix, where no page is.
                foreach (var above in RoutePaths.Prefixes(next).Reverse())
                {
                    hop ??= await state.ManualRedirectAsync(site.Id, hopLocale, above, prefix: true, entry.Id, ct).ConfigureAwait(false);
                }
                if (await state.RouteHolderAsync(site.Id, hopLocale, next, Guid.Empty, ct).ConfigureAwait(false) is not null)
                {
                    break;
                }
            }
            // A path that matched nothing exactly is looked up again lower-cased, as resolve does. A target that differs
            // only in letter case from this redirect is allowed (a static file or another app may answer it, and resolve
            // treats a retry that leads back to the asked path as a miss); a chain through another redirect back to this
            // path is still a loop.
            var reached = next;
            if (hop is null && RoutePaths.FoldedPath(site, next) is { } folded)
            {
                hopLocale = site.PathsNameLocale ? site.LocaleOfPath(folded) : locale;
                if (await state.RouteHolderAsync(site.Id, hopLocale, folded, Guid.Empty, ct).ConfigureAwait(false) is null)
                {
                    hop = await state.ManualRedirectAsync(site.Id, hopLocale, folded, prefix: false, entry.Id, ct).ConfigureAwait(false);
                    if (hop is null)
                    {
                        foreach (var above in RoutePaths.Prefixes(folded).Reverse())
                        {
                            hop ??= await state.ManualRedirectAsync(site.Id, hopLocale, above, prefix: true, entry.Id, ct).ConfigureAwait(false);
                        }
                    }
                    reached = folded;
                    if (hops > 0 && Reaches(folded, path, prefix))
                    {
                        throw Loop();
                    }
                }
            }
            if (hop is null)
            {
                break;
            }
            if (hop.Status == RedirectRules.Gone)
            {
                break;
            }
            at = Led(hop, RouteRow.CleanLocation(hop.Location) ?? Written((await FirstLiveRouteAsync(state, site, hop.Locale, hop.EntryId, ct).ConfigureAwait(false))?.Path),
                reached == next ? at : RequestedPath.OfServer(reached, null));
        }
        IReadOnlyList<RouteRow> rows = [row];
        state.SetRedirects(entry.Id, rows);
        return rows;

        ProblemException Loop() => Fail.Validation(ValidationReason.RedirectLoop, "The redirect would loop",
            $"'{from}' would redirect to '{target}', which leads back to '{path}'.",
            "Point the redirect at a page that isn't redirected back.", [new ProblemError("/fields/to", "redirectLoop", "The redirect leads back to itself")]);

        static bool Reaches(string at, string path, bool prefix) =>
            at == path || (prefix && at.StartsWith(path == "/" ? "/" : path + "/", StringComparison.Ordinal));

        static string? Written(string? page) => page is null ? null : RequestedPath.OfServer(page, null).Written;

        // The path a visitor at one is sent to, as a request for it is matched, or null on another host: what a person wrote, with what a
        // prefix redirect keeps of the path at its end, as resolve adds it.
        static RequestedPath? Led(RouteRow redirect, string? to, RequestedPath from)
        {
            var rest = redirect.Kind == RouteRow.PrefixRedirect ? from.Below(redirect.Path) : "";
            var address = rest.Length > 0 ? to?.TrimEnd('/') + "/" + rest : to;
            return to is not null && from.Follow(address!) is { Host: RequestedPath.OwnHost } url ? RequestedPath.OfUrl(url) : null;
        }
    }

    /// <summary>
    /// Refuses a redirect the publish publishes from a path that a page comes to along with what this publish or an earlier change moves above it
    /// (#344), as <see cref="PlanRedirectAsync"/> does one from any other page's path. A page that comes to a path redirected already is served
    /// there, so only the publish's own redirects count.
    /// </summary>
    private static async ValueTask CheckRedirectsAsync(FutureState state, IReadOnlyList<EntryOutcome> outcomes, ICollection<ChangesetProblem>? problems, CancellationToken ct)
    {
        // Two never have one path (PlanRedirectAsync).
        var redirects = outcomes.SelectMany(o => o.Redirects, (o, r) => (Outcome: o, Route: r)).Where(r => r.Route.Kind == RouteRow.Redirect)
            .ToDictionary(r => (r.Route.SiteId, r.Route.Locale, r.Route.Path), r => r.Outcome);
        if (redirects.Count == 0)
        {
            return;
        }
        var brought = await state.BroughtToAsync(redirects.Keys, ct).ConfigureAwait(false);
        foreach (var (from, outcome) in redirects)
        {
            if (brought.TryGetValue(from, out var page))
            {
                var refused = Name(outcome, RedirectFromPage(from.Path, page));
                if (problems is null)
                {
                    throw refused;
                }
                problems.Add(new ChangesetProblem(refused.Entry, refused.Problem));
            }
        }
    }

    private static ProblemException RedirectFromPage(string path, Guid page) =>
        Fail.Conflict(ConflictReason.RouteTaken, $"The page '{page}' is published at '{path}', so a redirect from there would never apply.",
            "Redirect another path, or unpublish or move that page.", [new ProblemError("/fields/from", "routeTaken", $"'{path}' is a page")]);

    private static async ValueTask<RouteRow?> FirstLiveRouteAsync(FutureState state, SiteDefinition site, string locale, Guid entryId, CancellationToken ct)
    {
        foreach (var candidate in site.FallbackChain(locale))
        {
            if (await state.CanonicalRouteAsync(site.Id, candidate, entryId, ct).ConfigureAwait(false) is { } route)
            {
                return route;
            }
        }
        return null;
    }

    /// <summary>
    /// The locale whose URLs a published manual redirect's from-path is among, or null when its values don't say (which
    /// <see cref="PlanRedirectAsync"/> refuses when it plans the route). The required-reference check asks this too, so
    /// the two agree which locale's URLs the redirect's target belongs to.
    /// </summary>
    internal static string? RedirectLocale(ContentSchema schema, LoadedEntry after)
    {
        if (after.Entry.SiteId is not { } siteId || schema.FindSite(siteId) is not { } site)
        {
            return null;
        }
        return RedirectLocale(schema, siteId, after.Type, Publishing.PublishedValues(after, site.DefaultLocale));
    }

    /// <summary>The locale a manual redirect's published values put its from-path in, from the values of one published version.</summary>
    internal static string? RedirectLocale(ContentSchema schema, string? siteId, ContentTypeSchema type, JsonObject publishedData) =>
        siteId is not null && schema.FindSite(siteId) is { } site
            ? ReadRedirectSource(site, type.Upgrade(publishedData)).Locale
            : null;

    /// <summary>The route cache tag a manual redirect's answer carries for the values of one published version.</summary>
    internal static IReadOnlyList<string> RedirectCacheTags(ContentSchema schema, string? siteId, ContentTypeSchema type, JsonObject? publishedData) =>
        siteId is not null && publishedData is not null && RedirectLocale(schema, siteId, type, publishedData) is { } locale
            ? [$"r:{siteId}:{locale}"]
            : [];

    /// <summary>
    /// Why a manual redirect's <c>from</c> isn't a path only: its query or fragment isn't looked at, or null when it is a path
    /// (docs/spec/03-content-model.md#routes). Publishing refuses it and a draft write warns of it with the same words.
    /// </summary>
    internal static string? RedirectFromQueryOrFragment(string from)
    {
        var cut = from.IndexOfAny(['?', '#']);
        if (cut < 0)
        {
            return null;
        }
        var kind = from[cut] == '?' ? "query" : "fragment";
        return $"'from' is '{from}'; a redirect is from a path, and the {kind} isn't looked at. Leave out '{from[cut..]}' to redirect every request for '{from[..cut]}'.";
    }

    /// <summary>A manual redirect's from-path, whether it is a prefix, and the locale whose URLs it is among.</summary>
    /// <param name="Problem">Why the locale can't be worked out (fromLocale unknown, missing on a host-per-locale site, or at odds with the path's prefix).</param>
    internal sealed record RedirectSource(string From, bool Prefix, string? Path, string? Locale, ProblemException? Problem);

    /// <summary>
    /// Reads a manual redirect's from-path and locale from its published values. <see cref="RedirectSource.Path"/> is
    /// null when `from` isn't a path. It is the path a request for `from` is matched on, so decoded; the field keeps what was written.
    /// </summary>
    internal static RedirectSource ReadRedirectSource(SiteDefinition site, JsonObject values)
    {
        var from = ((string?)values["from"] ?? "").Trim();
        var prefix = from.EndsWith("/*", StringComparison.Ordinal);
        var path = from is "" or "/*" ? null : RequestedPath.AsGiven(prefix ? from[..^2] : from).Normalized;
        if (path is null || RoutePaths.IsTooLong(path) || !from.StartsWith('/'))
        {
            return new RedirectSource(from, prefix, null, null, null);
        }
        // The locale whose URLs the path is among: its prefix says it, or with a host per locale the redirect names it.
        var named = ((string?)values["fromLocale"])?.Trim() is { Length: > 0 } given ? given : null;
        if (named is not null && !site.Locales.Contains(named))
        {
            return new RedirectSource(from, prefix, path, null, Invalid("/fields/fromLocale",
                $"'fromLocale' is '{named}', which isn't a locale of '{site.Id}' ({string.Join(", ", site.Locales)})."));
        }
        if (site.PathsNameLocale)
        {
            var locale = site.LocaleOfPath(path);
            if (named is not null && named != locale)
            {
                return new RedirectSource(from, prefix, path, null, Invalid("/fields/fromLocale",
                    $"'fromLocale' is '{named}', but '{from}' is a path in '{locale}' on '{site.Id}' (its locale prefix says so). Leave fromLocale out, or make it '{locale}'."));
            }
            return new RedirectSource(from, prefix, path, locale, null);
        }
        if (named is null)
        {
            return new RedirectSource(from, prefix, path, null, Invalid("/fields/fromLocale",
                $"'{site.Id}' serves each locale on its own host, so '{from}' doesn't say which locale's URLs it is among: set fromLocale ({string.Join(", ", site.Locales)})."));
        }
        return new RedirectSource(from, prefix, path, named, null);
    }

    private static ProblemException Invalid(string pointer, string message) =>
        Fail.Validation(ValidationReason.FieldInvalid, "A field value is invalid", message, null, [new ProblemError(pointer, "fieldInvalid", message)]);

    private static ProblemException RedirectRuleProblem(RedirectProblem problem) =>
        problem.Code == "requiredMissing"
            ? Fail.Validation(ValidationReason.RequiredMissing, "The entry can't be published", problem.Message,
                "Set the fields listed in 'errors' on the draft, then publish again.", [new ProblemError(problem.Pointer, problem.Code, problem.Message)])
            : Invalid(problem.Pointer, problem.Message);

    // Writing

    /// <summary>The result of writing an entry's routes.</summary>
    public sealed record RouteChanges(IReadOnlyList<Guid> Moved, IReadOnlyList<string> CacheTags)
    {
        /// <summary>The paths this entry's routes left, for the publish's single route-history write.</summary>
        public IReadOnlyList<RouteHistoryRow> History { get; init; } = [];
    }

    /// <summary>
    /// Writes an entry's own routes: removes the ones it no longer has, inserts the new ones, and reports each path it
    /// left for the publish's route-history write. With <paramref name="earlier"/>
    /// (<see cref="EntryPlan.EarlierPaths"/>) the old path is where the page was before its prefix moved:
    /// <paramref name="existing"/> has it below the prefix's new path, where it never was. Descendant routes move
    /// together for the whole publish (<see cref="Publisher"/>).
    /// </summary>
    public static async ValueTask<RouteChanges> WriteRoutesAsync(OperationContext ctx, LoadedEntry after, IReadOnlyList<RouteRow> planned, IReadOnlyList<RouteRow> existing,
        CancellationToken ct, IReadOnlyDictionary<(string Site, string Locale), (string Path, bool PrefixTaken)>? earlier = null,
        IReadOnlyDictionary<(string Site, string Locale), string>? earlierFallback = null)
    {
        var entryId = after.Entry.Id;
        var tags = new List<string>();
        var expiry = RedirectExpiry(ctx);
        var history = new List<RouteHistoryRow>();

        foreach (var old in existing.Where(e => !planned.Any(p => Same(p, e))))
        {
            await ctx.Content.DeleteEntryRouteAsync(old.SiteId, old.Locale, entryId, old.Kind, ct).ConfigureAwait(false);
        }
        foreach (var route in planned.Where(p => !existing.Any(e => Same(p, e))))
        {
            await ctx.Content.InsertEntryRouteAsync(route, ct).ConfigureAwait(false);
        }

        foreach (var key in existing.Concat(planned).Select(r => (r.SiteId, r.Locale)).Distinct())
        {
            var before = existing.Where(r => r.SiteId == key.SiteId && r.Locale == key.Locale).ToList();
            var now = planned.Where(r => r.SiteId == key.SiteId && r.Locale == key.Locale).ToList();
            var oldCanonical = before.FirstOrDefault(r => r.Kind == RouteRow.Canonical);
            var newCanonical = now.FirstOrDefault(r => r.Kind == RouteRow.Canonical);
            var oldPath = (oldCanonical ?? before.FirstOrDefault())?.Path;
            var newPath = (newCanonical ?? now.FirstOrDefault())?.Path;
            // A path the page leaves keeps working: its canonical path, or its fallback path when it becomes its own there;
            // another route (canonical or fallback) at the same path still serves the page.
            var leftRoute = oldPath is not null && before.Any(r => (r.Kind is RouteRow.Canonical or RouteRow.Fallback) && r.Path == oldPath)
                && !now.Any(r => (r.Kind is RouteRow.Canonical or RouteRow.Fallback) && r.Path == oldPath)
                ? before.FirstOrDefault(r => r.Path == oldPath && r.Kind is (RouteRow.Canonical or RouteRow.Fallback)) : null;
            var left = leftRoute?.Path;
            var leftKind = leftRoute?.Kind ?? oldCanonical?.Kind ?? RouteRow.Canonical;
            if (earlier is not null && earlier.TryGetValue(key, out var was) && (left is not null || was.PrefixTaken))
            {
                left = was.Path == newCanonical?.Path ? null : was.Path;
            }
            if (left is not null && leftKind == RouteRow.Fallback && earlierFallback is not null && earlierFallback.TryGetValue(key, out var wasFallback))
            {
                left = wasFallback == newPath ? null : wasFallback;
            }
            if (left is not null)
            {
                // Route history is decided once for the whole publish, after every route and anchor is written.
                history.Add(new RouteHistoryRow(key.SiteId, key.Locale, left, entryId, leftKind, ctx.Now, expiry, Replaces: true));
            }
            if (oldPath != newPath)
            {
                tags.Add($"r:{key.SiteId}:{key.Locale}");
            }
        }
        return new RouteChanges([], tags) { History = history };
    }

    /// <summary>Whether a stored route is the planned one, so that writing the entry leaves its row alone.</summary>
    private static bool Same(RouteRow a, RouteRow b) =>
        a.SiteId == b.SiteId && a.Locale == b.Locale && a.Kind == b.Kind && a.Path == b.Path && a.AnchorKey == b.AnchorKey && a.AnchorEntryId == b.AnchorEntryId &&
        a.Status == b.Status;

    /// <summary>
    /// The URLs that a publish's pages had below their mount's or reference prefix's earlier paths, of the pages whose routes
    /// there the publish replaces (#201). Only the anchor's prefix redirects know those URLs, and they lead below the anchor's
    /// present path: after the anchor's next move they would miss the redirect at the path a page left. Each page gets a
    /// redirect of its own below every path the anchor left while the page was there, dated and ending as that prefix redirect
    /// is. Read before the publish moves any anchor, written by <see cref="KeepEarlierPathsAsync"/>: an anchor that moves back
    /// over an earlier path removes the prefix redirect there.
    /// </summary>
    public static async ValueTask<List<RouteRow>> EarlierPathsAsync(OperationContext ctx, IReadOnlyList<EntryOutcome> outcomes,
        IReadOnlyDictionary<Guid, IReadOnlyList<RouteRow>> existing, CancellationToken ct)
    {
        var left = outcomes
            .SelectMany(o => existing[o.After.Entry.Id].Where(r => r is { Kind: RouteRow.Canonical or RouteRow.Fallback, AnchorRouteId: not null } && !o.Routes.Any(p => Same(p, r))))
            .ToList();
        if (left.Count == 0)
        {
            return [];
        }
        var prefixes = (await ctx.Content.GetPrefixRedirectsAsync([.. left.Select(r => r.AnchorRouteId!.Value).Distinct()], ct).ConfigureAwait(false)).ToLookup(p => p.AnchorId);
        return [.. left
            .SelectMany(route => prefixes[route.AnchorRouteId!.Value].Where(p => p.CreatedAt > route.CreatedAt).Select(p =>
                new RouteRow(route.SiteId, route.Locale, RouteRow.Join(p.Path, route.StoredPath), route.EntryId, RouteRow.Redirect, p.CreatedAt)
                {
                    AnchorPath = p.Path, LeftKind = route.Kind, Status = 301, ExpiresAt = p.ExpiresAt,
                }))];
    }

    /// <summary>
    /// Writes the redirects from <see cref="EarlierPathsAsync"/> and <see cref="MoveAnchorAsync"/>, when there is no
    /// publishing pipeline around them (a schema plan with no live page to reroute): the same single history write.
    /// </summary>
    public static ValueTask KeepEarlierPathsAsync(OperationContext ctx, IReadOnlyList<RouteRow> earlier, CancellationToken ct) =>
        earlier.Count == 0 ? ValueTask.CompletedTask : WriteHistoryAsync(ctx, [.. earlier.Select(ToHistoryRow)], ct);

    /// <summary>An earlier-prefix candidate as the history write takes it (not replacing a newer history redirect there).</summary>
    public static RouteHistoryRow ToHistoryRow(RouteRow route) =>
        new(route.SiteId, route.Locale, route.Path, route.EntryId, route.LeftKind ?? RouteRow.Canonical, route.CreatedAt, route.ExpiresAt, Replaces: false)
        {
            AnchorPath = route.AnchorPath,
        };

    /// <summary>
    /// The one place route history is decided for a publish, after every route and anchor is written. Per path, a route
    /// that left now wins over an earlier-prefix candidate; among routes that left now (all dated now) the page that was
    /// served there is canonical over fallback, then the oldest fallback entry. Among earlier-prefix candidates the newest
    /// date wins, then canonical over fallback and the oldest entry. Storage writes one redirect per path, only where no
    /// canonical or fallback route is live now.
    /// </summary>
    public static async ValueTask WriteHistoryAsync(OperationContext ctx, IReadOnlyList<RouteHistoryRow> left, CancellationToken ct)
    {
        if (left.Count == 0)
        {
            return;
        }
        var redirects = left.GroupBy(r => (r.SiteId, r.Locale, r.Path))
            .Select(group =>
            {
                var now = group.Where(r => r.Replaces).ToList();
                return now.Count > 0
                    ? now.OrderBy(r => r.LeftKind == RouteRow.Canonical ? 0 : 1).ThenBy(r => r.EntryId.ToString(), StringComparer.Ordinal).First()
                    : group.OrderByDescending(r => r.CreatedAt).ThenBy(r => r.LeftKind == RouteRow.Canonical ? 0 : 1)
                        .ThenBy(r => r.EntryId.ToString(), StringComparer.Ordinal).First();
            })
            .ToList();
        await ctx.Content.WriteHistoryRedirectsAsync(redirects, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes an anchor at its path (<paramref name="current"/> is its stored row, null for a new one). The move removes the
    /// prefix redirects that other anchors left at the path it takes and at the path it leaves (#278): the URLs that only
    /// those knew, of the pages still below the other anchors, are added to <paramref name="earlier"/> for
    /// <see cref="KeepEarlierPathsAsync"/>.
    /// </summary>
    /// <remarks>
    /// Two types can have one prefix (<c>a/{category.slug}</c> in both patterns): two anchors at one path. Each has a prefix redirect
    /// of its own from every path they left together, which lead to the same place while they stay together, so a rename of the
    /// category writes nothing per page. When they part (a schema plan gives one another pattern), only one keeps its prefix
    /// redirects from those paths: the pages below the one that moves first get redirects of their own.
    /// </remarks>
    /// <param name="beside">The other anchors that may be or have been at one path with this one (the same entry's, or the site's other mounts, in the locale).</param>
    /// <param name="own">Whether to add the URLs behind the anchor's own prefix redirect at the path it takes too: for a schema plan, which moves
    /// its anchors before <see cref="EarlierPathsAsync"/> reads them.</param>
    public static async ValueTask MoveAnchorAsync(OperationContext ctx, RouteRow? current, RouteRow anchor, IEnumerable<AnchorMove> beside, List<RouteRow> earlier, CancellationToken ct,
        bool own = false)
    {
        var others = beside.ToLookup(b => b.Path == anchor.Path, b => b.Anchor.Id!.Value);
        List<Guid> along = [.. others[true]], apart = [.. others[false]];
        if (current?.Path != anchor.Path)
        {
            IReadOnlyList<string> paths = current is null ? [anchor.Path] : [anchor.Path, current.Path];
            earlier.AddRange(await ctx.Content.GetPathsBehindPrefixRedirectsAsync(anchor.SiteId, anchor.Locale, paths,
                own || current is null ? along : [.. along, current.Id!.Value], ctx.Now, ct).ConfigureAwait(false));
            if (current is not null && apart.Count > 0)
            {
                var prefixes = (await ctx.Content.GetPrefixRedirectsAsync([current.Id!.Value, .. apart], ct).ConfigureAwait(false)).ToLookup(p => p.AnchorId == current.Id, p => p.Path);
                var shared = prefixes[true].Intersect(prefixes[false], StringComparer.Ordinal).ToList();
                if (shared.Count > 0)
                {
                    // Those of the anchors that go along are each dealt with as they move.
                    earlier.AddRange(await ctx.Content.GetPathsBehindPrefixRedirectsAsync(anchor.SiteId, anchor.Locale, shared, [.. along, .. apart], ctx.Now, ct).ConfigureAwait(false));
                    await ctx.Content.DeletePrefixRedirectsAsync(current.Id.Value, shared, ct).ConfigureAwait(false);
                }
            }
        }
        await ctx.Content.SetAnchorAsync(anchor, along, RedirectExpiry(ctx), ct).ConfigureAwait(false);
    }

    /// <summary>A stored anchor, and the path where the publish or plan leaves it.</summary>
    public sealed record AnchorMove(RouteRow Anchor, string Path);

    /// <summary>
    /// Removes the mounts stored under keys the model no longer has, which a schema plan leaves when it renames a mount's
    /// settings type or field (#191): the published ones nothing is mounted under any more (their redirects keep working),
    /// and the layers' own.
    /// </summary>
    public static async ValueTask PruneMountsAsync(OperationContext ctx, CancellationToken ct)
    {
        var keys = ctx.Schema.Types.Where(t => t.Route?.Mount is not null).Select(t => t.Route!.AnchorKey!).Distinct(StringComparer.Ordinal).ToList();
        foreach (var site in ctx.Schema.Sites)
        {
            foreach (var anchor in (await ctx.Content.GetAnchorsAsync(site.Id, ct).ConfigureAwait(false)).Where(a => a.Kind == RouteRow.Mount && !keys.Contains(a.AnchorKey!)))
            {
                await ctx.Content.DeleteAnchorIfUnusedAsync(site.Id, anchor.Locale, RouteRow.Mount, anchor.AnchorKey!, null, ct).ConfigureAwait(false);
            }
        }
        await ctx.Content.DeleteLayerMountsExceptAsync(keys, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Brings the anchors in line with what was just written: each site's mounts (one row per mount key and locale, moved
    /// in place with one prefix redirect, removed when nothing is below them), and the reference prefixes keyed by the
    /// given entries. Returns the anchors that were there and moved, at their new paths, and adds to <paramref name="earlier"/>
    /// what <see cref="MoveAnchorAsync"/> finds.
    /// </summary>
    public static async ValueTask<IReadOnlyList<RouteRow>> SyncAnchorsAsync(OperationContext ctx, IReadOnlyCollection<string> siteIds, IReadOnlyCollection<Guid> entries,
        IReadOnlyCollection<(string Site, string Locale, string Key, Guid Entry)> released, List<RouteRow> earlier, CancellationToken ct)
    {
        var state = new FutureState(ctx);
        var moved = new List<RouteRow>();
        var mounts = ctx.Schema.Types.Where(t => t.Route?.Mount is not null).Select(t => (Key: t.Route!.AnchorKey!, Token: t.Route.Mount!)).DistinctBy(m => m.Key).ToList();
        foreach (var site in siteIds.Select(id => ctx.Schema.FindSite(id)).OfType<SiteDefinition>())
        {
            if (mounts.Count == 0)
            {
                continue;
            }
            var stored = await ctx.Content.GetAnchorsAsync(site.Id, ct).ConfigureAwait(false);
            foreach (var locale in site.Locales)
            {
                var desiredOf = new Dictionary<string, (string Path, Guid Page)>(StringComparer.Ordinal);
                foreach (var (key, token) in mounts)
                {
                    if (await state.MountAsync(site, locale, token.SettingsType!, token.Field!, ct).ConfigureAwait(false) is { } mount)
                    {
                        desiredOf[key] = (mount.Path, mount.Page);
                    }
                }
                var there = stored.Where(a => a.Kind == RouteRow.Mount && a.Locale == locale)
                    .Select(a => new AnchorMove(a, desiredOf.TryGetValue(a.AnchorKey!, out var to) ? to.Path : a.Path)).ToList();
                foreach (var (key, _) in mounts)
                {
                    var current = there.FirstOrDefault(m => m.Anchor.AnchorKey == key)?.Anchor;
                    if (desiredOf.TryGetValue(key, out var desired))
                    {
                        await MoveAnchorAsync(ctx, current, new RouteRow(site.Id, locale, desired.Path, desired.Page, RouteRow.Mount, ctx.Now) { AnchorKey = key },
                            there.Where(m => m.Anchor.AnchorKey != key), earlier, ct).ConfigureAwait(false);
                        if (current is not null && current.Path != desired.Path)
                        {
                            moved.Add(current with { Path = desired.Path });
                        }
                    }
                    else if (current is not null)
                    {
                        await ctx.Content.DeleteAnchorIfUnusedAsync(site.Id, locale, RouteRow.Mount, key, null, ct).ConfigureAwait(false);
                    }
                }
            }
        }
        var anchorsOf = entries.Count == 0 ? null : await ctx.Content.GetAnchorsOfEntriesAsync([.. entries.Distinct()], ct).ConfigureAwait(false);
        foreach (var entryId in entries)
        {
            var there = new List<(RouteRow Anchor, string? Desired)>();
            foreach (var anchor in anchorsOf![entryId])
            {
                var site = ctx.Schema.FindSite(anchor.SiteId);
                there.Add((anchor, site is null ? null : await ReferencePrefixAsync(ctx, state, site, anchor.Locale, anchor.AnchorKey!, entryId, ct).ConfigureAwait(false)));
            }
            foreach (var (anchor, desired) in there)
            {
                if (desired is null)
                {
                    await ctx.Content.DeleteAnchorIfUnusedAsync(anchor.SiteId, anchor.Locale, RouteRow.Anchor, anchor.AnchorKey!, entryId, ct).ConfigureAwait(false);
                }
                else if (desired != anchor.Path)
                {
                    await MoveAnchorAsync(ctx, anchor, anchor with { Path = desired, CreatedAt = ctx.Now },
                        there.Where(o => o.Anchor.Id != anchor.Id && o.Anchor.SiteId == anchor.SiteId && o.Anchor.Locale == anchor.Locale)
                            .Select(o => new AnchorMove(o.Anchor, o.Desired ?? o.Anchor.Path)), earlier, ct).ConfigureAwait(false);
                    moved.Add(anchor with { Path = desired });
                }
            }
        }
        foreach (var (site, locale, key, entry) in released.Distinct())
        {
            await ctx.Content.DeleteAnchorIfUnusedAsync(site, locale, RouteRow.Anchor, key, entry, ct).ConfigureAwait(false);
        }
        return moved;
    }
}
