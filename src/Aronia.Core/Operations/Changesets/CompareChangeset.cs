using System.Text.Json.Serialization;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Changesets;

[Operation("changesets.compare", Effect = Effect.Read, Scope = Scopes.ContentRead,
    Summary = "What a changeset changes on its pages, before and after, a page of entries at a time in entry id order (M24): each entry's kind (changed, created, deleted, unpublished, moved), its parts' before, after and current version ids (a published changeset) or draft revisions (an open one), whether a part was published again since (changedAgain), whether a replaced version is missing (beforeMissing), and its own pages (today's path and tree key, and the path it had before); an entry without a page of its own (an author, an image) names a published page that shows it (shownOn: the first that references it). Both sides show today's visibility (visibility: current). An abandoned changeset has nothing to compare.")]
[HttpEndpoint("GET", "changesets/{changeset}/compare")]
[OperationExample("Compare a changeset on its pages", """{ "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01" }""")]
[OperationExample("The next page", """{ "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "limit": 200, "cursor": "AQGV87AaK3w9jk9aa3yNngEBlfOiWxx9Lo86S1xtfo-QXCF5DA" }""")]
[OperationReasons(NotFoundReason.Changeset, ConflictReason.ChangesetNotOpen, UsageReason.BadCursor)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CompareChangeset : IOperation<ChangesetComparison>
{
    public required Guid Changeset { get; init; }

    /// <summary>How many entries per page: 1 to 500, default 50.</summary>
    [System.ComponentModel.DataAnnotations.Range(1, 500)]
    public int? Limit { get; init; }

    /// <summary>The <c>next</c> of the previous page.</summary>
    public string? Cursor { get; init; }
}

/// <summary>
/// A changeset compared on its pages (M24). <see cref="Visibility"/> is always <c>current</c>: both sides show the entries' visibility as
/// it is now, so a visibility change the changeset made isn't undone on the before side.
/// </summary>
public sealed record ChangesetComparison(Guid Changeset, string State, IReadOnlyList<ComparedEntry> Entries)
{
    public required int Total { get; init; }

    public string? Next { get; init; }

    /// <summary>When a published changeset published; null for an open one.</summary>
    public DateTimeOffset? PublishedAt { get; init; }

    /// <summary>Who published it (the actor of the versions it published); null for an open one, or one that published no version.</summary>
    public ActorView? PublishedBy { get; init; }

    /// <summary>The visibility both sides show: <c>current</c>, today's.</summary>
    public string Visibility { get; init; } = "current";
}

/// <summary>
/// An entry a changeset changes: its kind (<c>changed</c>, <c>created</c>, <c>deleted</c>, <c>unpublished</c> for the whole entry
/// taken down, <c>moved</c>), its parts and its own pages. Of an entry in a site the reader's grants leave out, only the id and type.
/// </summary>
public sealed record ComparedEntry(Guid Entry, string Type, string? Title, string Kind, IReadOnlyList<ComparedPart> Parts, IReadOnlyList<ComparedPage> Pages)
{
    /// <summary>
    /// True for an entry of a site you don't read: its title, parts and pages are left out, which isn't the same as having none. Left out otherwise.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Unreadable { get; init; }

    /// <summary>A part of it published again since the changeset published (the newest such publish); null for an open changeset.</summary>
    public ChangedAgain? ChangedAgain { get; init; }

    /// <summary>A version the changeset replaced isn't in this database (a sync, a restore): the before side shows that part as published now.</summary>
    public bool BeforeMissing { get; init; }

    /// <summary>
    /// For an entry without a page of its own (no <see cref="ComparedEntry.Pages"/>): a published page that shows it, the first whose
    /// published version references it (by the page's id); null when none does, or none the reader's grants read.
    /// </summary>
    public ComparedShownOn? ShownOn { get; init; }
}

/// <summary>A page that shows an entry without one of its own: the page's entry, its title, and its address now (the same on both sides).</summary>
public sealed record ComparedShownOn(Guid Entry, string? Title, string Site, string Locale, string Path);

/// <summary>
/// A part (null locale: the invariant part). Of a published changeset: the version it replaced (<see cref="Before"/>, null when it
/// created the part or it wasn't published), the one it published (<see cref="After"/>, null when it unpublished the part) and the one
/// published now (<see cref="Current"/>). Of an open changeset: the published version (<see cref="Before"/> and <see cref="Current"/>)
/// and its draft's <see cref="Revision"/>.
/// </summary>
public sealed record ComparedPart(string? Locale, Guid? Before, Guid? After, Guid? Current)
{
    public long? Revision { get; init; }
}

/// <summary>Who published a part again since, and when.</summary>
public sealed record ChangedAgain(ActorView By, DateTimeOffset At);

/// <summary>
/// A page of the entry in a site and locale: its path now (null without one), its place in the tree (its sort key), and the path it had
/// before the changeset when that differs (it renamed or moved the page), or for a page it took down, its last path.
/// </summary>
public sealed record ComparedPage(string Site, string Locale, string? Path, string? Key, string? PreviousPath);

internal sealed class CompareChangesetHandler : IOperationHandler<CompareChangeset, ChangesetComparison>
{
    public async ValueTask<ChangesetComparison> Handle(CompareChangeset op, OperationContext ctx, CancellationToken ct)
    {
        var changeset = await ChangesetRules.GetAsync(ctx, op.Changeset, ct).ConfigureAwait(false);
        if (changeset.State == ChangesetStates.Abandoned)
        {
            throw Fail.Conflict(ConflictReason.ChangesetNotOpen, $"The changeset '{changeset.Id}' was abandoned: it changed nothing to compare.",
                "Compare an open or a published changeset.");
        }
        var after = op.Cursor is { Length: > 0 } cursor ? DiffCursor.Decode(cursor, changeset.Id) : (Guid?)null;
        var limit = op.Limit ?? 50;
        var published = changeset.State == ChangesetStates.Published;
        var versions = published ? await ctx.Content.GetChangesetPublishedVersionsAsync(changeset.Id, ct).ConfigureAwait(false) : [];
        var changes = await ctx.Content.GetChangesAsync(changeset.Id, ct).ConfigureAwait(false);
        List<Guid> ids;
        int total;
        if (published)
        {
            var all = versions.Select(v => v.EntryId).Concat(changes.Select(c => c.EntryId)).Distinct().Order().ToList();
            total = all.Count;
            ids = [.. all.Where(id => after is null || id.CompareTo(after.Value) > 0).Take(limit + 1)];
        }
        else
        {
            var (listed, count) = await ctx.Content.ListChangesetEntriesAsync(changeset.Id, after, limit + 1, ct).ConfigureAwait(false);
            (ids, total) = ([.. listed], count);
        }
        var page = ids.Take(limit).ToList();
        var next = ids.Count > limit ? DiffCursor.Encode(changeset.Id, page[^1]) : null;
        var inputs = await EntryLoader.SummaryInputsAsync(ctx, page, ct).ConfigureAwait(false);
        var routes = (await ctx.Content.GetCanonicalRoutesAsync(page, ct).ConfigureAwait(false)).ToLookup(r => r.EntryId);
        var placements = (await ctx.Content.GetPlacementsAsync(page, ct).ConfigureAwait(false)).ToLookup(p => p.EntryId);
        var mine = versions.Where(v => page.Contains(v.EntryId)).ToList();
        var parentIds = mine.SelectMany(v => v.ParentVersionIds).Distinct().ToList();
        var parents = parentIds.Count == 0 ? new Dictionary<Guid, VersionRow>()
            : (await ctx.Content.GetVersionsAsync(parentIds, ct).ConfigureAwait(false)).ToDictionary(v => v.Id);
        // Each part's live version on both sides, from the publication events in log order (the versions by time for an entry without them).
        var sides = published ? await PublicationHistory.SidesAsync(ctx, changeset.Id, page, ct).ConfigureAwait(false) : [];
        var sideIds = sides.Values.SelectMany(s => s.Before.Values).Distinct().ToList();
        var present = sideIds.Count == 0 ? [] : (await ctx.Content.GetVersionsAsync(sideIds, ct).ConfigureAwait(false)).Select(v => v.Id).ToHashSet();
        var entries = new List<ComparedEntry>();
        var againBy = new List<(int Index, ActorRef By, DateTimeOffset At)>();
        foreach (var id in page)
        {
            var own = changes.Where(c => c.EntryId == id).ToList();
            var kind = Kind(own);
            if (!inputs.TryGetValue(id, out var input) || ctx.Schema.FindType(input.Entry.Type) is not { } type)
            {
                entries.Add(new ComparedEntry(id, input?.Entry.Type ?? "", null, kind, [], []));
                continue;
            }
            if (!ctx.Actor.ReadsSite(input.Entry.SiteId))
            {
                // An entry of a site a grant's site limit leaves out: named, nothing more (as changesets.diff does).
                entries.Add(new ComparedEntry(id, input.Entry.Type, null, kind, [], []) { Unreadable = true });
                continue;
            }
            LoadedEntry loaded;
            try
            {
                loaded = EntryLoader.Load(ctx, published ? input with { Drafts = [] } : input, published ? null : changeset.Id);
            }
            catch (ProblemException)
            {
                entries.Add(new ComparedEntry(id, input.Entry.Type, null, kind, [], []));
                continue;
            }
            var parts = new List<ComparedPart>();
            (ActorRef By, DateTimeOffset At)? again = null;
            var missing = false;
            if (published)
            {
                var publishedAt = changeset.PublishedAt!.Value;
                foreach (var part in loaded.AllParts)
                {
                    var version = mine.FirstOrDefault(v => v.EntryId == id && v.Locale == part.Locale);
                    var current = part.Part.PublishedVersionId;
                    var unpublished = own.Any(c => c.Kind == ChangeKinds.Unpublish && (c.Locale == part.Locale || c.Locale is null)) || own.Any(c => c.Kind == ChangeKinds.Delete);
                    Guid? before;
                    if (sides.TryGetValue(id, out var side))
                    {
                        var key = PublicationHistory.Key(part);
                        Guid? then = side.Before.TryGetValue(key, out var b) ? b : null;
                        Guid? now = side.After.TryGetValue(key, out var a) ? a : null;
                        if (version is null && !unpublished)
                        {
                            continue;
                        }
                        // A replaced version that isn't in this database (a sync, a restore) is missing: the before side reads it as published now.
                        var gone = then is { } t && !present.Contains(t);
                        missing |= gone;
                        parts.Add(new ComparedPart(part.IsInvariant ? null : part.Locale, gone ? null : then, now, current));
                        continue;
                    }
                    if (version is not null && own.Any(c => c.Kind == ChangeKinds.Restore))
                    {
                        // A restored entry was deleted before it: nothing was live to replace.
                        before = null;
                    }
                    else if (version is not null)
                    {
                        before = version.ParentVersionIds.Select(p => parents.GetValueOrDefault(p)).FirstOrDefault(p => p is { Kind: VersionRow.Published })?.Id
                            ?? (await ctx.Content.GetVersionAsOfAsync(id, part.Locale, publishedAt.AddTicks(-1), ct).ConfigureAwait(false))?.Id;
                        missing |= before is null && version.ParentVersionIds.Any(p => !parents.ContainsKey(p));
                    }
                    else if (unpublished)
                    {
                        // It published no version of the part, so the one live when it published is the one it took down.
                        before = (await ctx.Content.GetVersionAsOfAsync(id, part.Locale, publishedAt, ct).ConfigureAwait(false))?.Id;
                    }
                    else
                    {
                        continue;
                    }
                    parts.Add(new ComparedPart(part.IsInvariant ? null : part.Locale, before, version?.Id, current));
                }
                // Published again since: a part's current version is a later one than this changeset's.
                var later = parts.Where(p => p.Current is not null && p.Current != p.After && p.Current != p.Before).Select(p => p.Current!.Value).ToList();
                if (later.Count > 0)
                {
                    var newest = (await ctx.Content.GetVersionsAsync(later, ct).ConfigureAwait(false)).Where(v => v.CreatedAt > publishedAt).MaxBy(v => v.CreatedAt);
                    again = newest is null ? null : (newest.Actor, newest.CreatedAt);
                }
            }
            else
            {
                foreach (var part in loaded.AllParts.Where(p => p.Draft is not null))
                {
                    parts.Add(new ComparedPart(part.IsInvariant ? null : part.Locale, part.Part.PublishedVersionId, null, part.Part.PublishedVersionId)
                    {
                        Revision = part.Draft!.Revision,
                    });
                }
            }
            var pages = new List<ComparedPage>();
            if (type.IsPage)
            {
                IReadOnlyList<RouteRow> history = [];
                if (published)
                {
                    history = await ctx.Content.GetRouteHistoryAsync(id, ct).ConfigureAwait(false);
                }
                var today = routes[id].ToList();
                var keys = today.Select(r => (r.SiteId, r.Locale)).Concat(history.Select(r => (r.SiteId, r.Locale))).Distinct();
                foreach (var (site, locale) in keys)
                {
                    var path = today.FirstOrDefault(r => r.SiteId == site && r.Locale == locale)?.Path;
                    // The path it had before: the redirect its publish left (a rename or a move), or a taken-down page's newest one.
                    var previous = published
                        ? history.Where(r => r.SiteId == site && r.Locale == locale && (path is null || r.CreatedAt == changeset.PublishedAt)).Select(r => r.Path).FirstOrDefault()
                        : null;
                    if (path is null && previous is null)
                    {
                        continue;
                    }
                    var placement = placements[id].FirstOrDefault(p => p.SiteId == site);
                    var key = placement?.SortKey ?? (type.IsTreePage ? (await ctx.Content.GetDraftPlaceAsync(id, ct).ConfigureAwait(false))?.SortKey : null);
                    pages.Add(new ComparedPage(site, locale, path, key, previous == path ? null : previous));
                }
            }
            var title = EntryLoader.Title(loaded.Type, loaded.CurrentFields(FindEntriesHandler.SummaryLocale(ctx, loaded)));
            if (again is { } since)
            {
                againBy.Add((entries.Count, since.By, since.At));
            }
            entries.Add(new ComparedEntry(id, input.Entry.Type, title, kind, parts, pages) { BeforeMissing = missing });
        }
        await ShownOnAsync(ctx, entries, ct).ConfigureAwait(false);
        // Who published again since, and who published the changeset, by the names Aronia knows for them now (one read).
        var publisher = published ? versions.FirstOrDefault()?.Actor : null;
        var names = await ActorNames.LoadAsync(ctx, againBy.Select(a => a.By.Id).Concat(publisher is null ? [] : [publisher.Id]), ct).ConfigureAwait(false);
        foreach (var (index, by, at) in againBy)
        {
            entries[index] = entries[index] with { ChangedAgain = new ChangedAgain(names.View(by), at) };
        }
        return new ChangesetComparison(changeset.Id, changeset.State, entries)
        {
            Total = total, Next = next, PublishedAt = changeset.PublishedAt, PublishedBy = publisher is null ? null : names.View(publisher),
        };
    }

    /// <summary>
    /// Names a page that shows each listed entry without a page of its own (its <see cref="ComparedEntry.ShownOn"/>): the first
    /// published referrer with a route, found for the whole page of entries in one read, with those pages' routes and titles in two more.
    /// </summary>
    private static async ValueTask ShownOnAsync(OperationContext ctx, List<ComparedEntry> entries, CancellationToken ct)
    {
        var without = entries.Where(e => e.Pages.Count == 0 && e.Title is not null).Select(e => e.Entry).ToList();
        if (without.Count == 0)
        {
            return;
        }
        var found = await ctx.Content.GetFirstReferringPagesAsync(without, ct).ConfigureAwait(false);
        if (found.Count == 0)
        {
            return;
        }
        var pageIds = found.Select(f => f.Page).Distinct().ToList();
        var routes = (await ctx.Content.GetCanonicalRoutesAsync(pageIds, ct).ConfigureAwait(false)).ToLookup(r => r.EntryId);
        var inputs = await EntryLoader.SummaryInputsAsync(ctx, pageIds, ct).ConfigureAwait(false);
        var shown = new Dictionary<Guid, ComparedShownOn>();
        foreach (var (entry, page, locale) in found)
        {
            // A reference from an invariant field (no locale) is shown on the page in every locale: the first route the reader reads.
            var route = routes[page].FirstOrDefault(r => (locale == PartRow.Invariant || r.Locale == locale) && ctx.Actor.ReadsSite(r.SiteId));
            if (route is null || !inputs.TryGetValue(page, out var input) || ctx.Schema.FindType(input.Entry.Type) is null)
            {
                continue;
            }
            string? title = null;
            try
            {
                var loaded = EntryLoader.Load(ctx, input with { Drafts = [] }, null);
                title = EntryLoader.Title(loaded.Type, loaded.CurrentFields(route.Locale));
            }
            catch (ProblemException)
            {
                // A page this reader can't load: named by its address alone.
            }
            shown[entry] = new ComparedShownOn(page, title, route.SiteId, route.Locale, route.Path);
        }
        for (var i = 0; i < entries.Count; i++)
        {
            if (shown.TryGetValue(entries[i].Entry, out var on))
            {
                entries[i] = entries[i] with { ShownOn = on };
            }
        }
    }

    /// <summary>What the changeset does to the entry, the strongest first: deleted, unpublished (the whole entry), created, moved, changed.</summary>
    private static string Kind(IReadOnlyList<ChangeRow> changes) =>
        changes.Any(c => c.Kind == ChangeKinds.Delete) ? "deleted"
        : changes.Any(c => c.Kind == ChangeKinds.Unpublish && c.Locale is null) ? "unpublished"
        : changes.Any(c => c.Kind == ChangeKinds.Create) ? "created"
        : changes.Any(c => c.Kind == ChangeKinds.Move) ? "moved"
        : "changed";
}
