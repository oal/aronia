using Aronia.Content;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// Refuses a publish after which a page below a moved mount or reference prefix would have the URL of a page below another
/// one, or of a page the publish itself puts there, and one after which a moved subtree has a page at the URL of one below
/// any (docs/spec/03-content-model.md#as-built-m2-d, collisions). Only where the publish leaves everything counts, so
/// anchors can swap paths; two anchors can be at one path, or one below the other, as long as their pages' URLs differ.
/// </summary>
/// <remarks>
/// Moving an anchor is one row however many pages are below it, so nothing here goes through them: first the anchors at,
/// above or below the new paths are read, and only where there is one are the routes of two compared, from the one with
/// fewer (<see cref="IContentStore.FindSharedPathsAsync"/>). Two that move together keep the URLs of their pages apart as they
/// were and aren't compared, which also lets a category or a mount page be renamed whose pages shared a URL before this check existed.
/// </remarks>
internal sealed class AnchorCollisions
{
    /// <summary>A tree page whose path changes, with the pages below it that move along and their new paths.</summary>
    public sealed record Subtree(string SiteId, string Locale, Guid Root, string From, string To, IReadOnlyList<(Guid Entry, string Path)> Pages);

    /// <summary>A stored anchor and where the publish leaves it.</summary>
    /// <param name="Returns">That is where it is stored, but an earlier change had moved it away.</param>
    private sealed record Placed(RouteRow Anchor, string Path, bool Returns = false)
    {
        public Guid Id => Anchor.Id!.Value;

        public bool Moves => Returns || Anchor.Path != Path;
    }

    private readonly Dictionary<Guid, (RouteRow Anchor, string? Path, bool Returns)> _known = [];

    /// <summary>Adds an anchor the publish decides the path of (null when it goes away with what is below it).</summary>
    /// <param name="returns"><see cref="FutureState.AnchorReturns"/>.</param>
    public void Add(RouteRow anchor, string? path, bool returns) => _known[anchor.Id!.Value] = (anchor, path, returns);

    public async ValueTask CheckAsync(FutureState state, IReadOnlyList<Subtree> subtrees, CancellationToken ct)
    {
        var content = state.Context.Content;
        var moves = _known.Values.Where(k => k.Path is not null).Select(k => new Placed(k.Anchor, k.Path!, k.Returns)).Where(p => p.Moves).ToList();
        if (moves.Count == 0 && subtrees.Count == 0)
        {
            return;
        }
        var near = await content.FindAnchorsNearAsync(
            [.. moves.Select(m => (m.Anchor.SiteId, m.Anchor.Locale, m.Path)).Concat(subtrees.Select(s => (s.SiteId, s.Locale, s.To))).Distinct()], ct).ConfigureAwait(false);
        List<Placed> all = [.. moves, .. near.Where(a => !_known.TryGetValue(a.Id!.Value, out var known) || (known.Path == a.Path && !known.Returns)).Select(a => new Placed(a, a.Path))];
        var at = all.ToLookup(p => (p.Anchor.SiteId, p.Anchor.Locale, p.Path));

        await CheckAnchorsAsync(state, all, at, ct).ConfigureAwait(false);
        await CheckPlannedAsync(state, at, ct).ConfigureAwait(false);
        await CheckSubtreesAsync(state, subtrees, at, ct).ConfigureAwait(false);
    }

    /// <summary>The routes stored below two anchors, at least one of which moves.</summary>
    private static async ValueTask CheckAnchorsAsync(FutureState state, List<Placed> all, ILookup<(string, string, string), Placed> at, CancellationToken ct)
    {
        var pairs = new List<(Placed Upper, Placed Lower)>();
        foreach (var lower in all)
        {
            foreach (var path in AtAndAbove(lower.Path))
            {
                pairs.AddRange(at[(lower.Anchor.SiteId, lower.Anchor.Locale, path)]
                    .Where(upper => (upper.Moves || lower.Moves) && (path != lower.Path || upper.Id.CompareTo(lower.Id) < 0) &&
                        Below(upper.Anchor.Path, lower.Anchor.Path) != Below(upper.Path, lower.Path))
                    .Select(upper => (upper, lower)));
            }
        }
        if (pairs.Count == 0)
        {
            return;
        }
        var wanted = pairs.Select(p => new AnchorPair(p.Lower.Anchor.SiteId, p.Lower.Anchor.Locale, p.Upper.Id, p.Lower.Id, Below(p.Upper.Path, p.Lower.Path)!)).ToList();
        // A page the publish itself changes has a planned route instead, compared on its own: those are read over.
        for (var limit = 20; ; limit *= 10)
        {
            var shared = await state.Context.Content.FindSharedPathsAsync(wanted, limit, ct).ConfigureAwait(false);
            foreach (var (n, upperEntry, lowerEntry, rest) in shared)
            {
                if (!state.Entries.ContainsKey(upperEntry) && !state.Entries.ContainsKey(lowerEntry))
                {
                    var (upper, lower) = pairs[n];
                    var path = RouteRow.Join(lower.Path, rest);
                    throw lower.Moves ? Taken(lower.Anchor, lower.Path, path, lowerEntry, upperEntry) : Taken(upper.Anchor, upper.Path, path, upperEntry, lowerEntry);
                }
            }
            if (shared.Count < limit)
            {
                return;
            }
        }
    }

    /// <summary>
    /// The routes below an anchor that moves, at a path planned for another page (in the tree or below any anchor). Those stored at a
    /// planned path that stay there are <see cref="FutureState.RouteHolderAsync"/>'s.
    /// </summary>
    private static async ValueTask CheckPlannedAsync(FutureState state, ILookup<(string, string, string), Placed> at, CancellationToken ct)
    {
        var planned = Under(at, state.AllPlannedRoutes.Where(r => r.Kind == RouteRow.Canonical), r => (r.SiteId, r.Locale, r.Path), (anchor, _) => anchor.Moves);
        foreach (var (anchor, routes) in planned)
        {
            foreach (var (entry, rest) in await state.Context.Content.FindAnchoredAtAsync(anchor.Id, routes.Keys, ct).ConfigureAwait(false))
            {
                if (!state.Entries.ContainsKey(entry))
                {
                    throw Taken(anchor.Anchor, anchor.Path, routes[rest].Path, entry, routes[rest].EntryId);
                }
            }
        }
    }

    /// <summary>The pages of moved subtrees, at the URL of a route stored below an anchor where the publish leaves that.</summary>
    private static async ValueTask CheckSubtreesAsync(FutureState state, IReadOnlyList<Subtree> subtrees, ILookup<(string, string, string), Placed> at, CancellationToken ct)
    {
        var pages = Under(at, subtrees.SelectMany(s => s.Pages.Select(p => (Subtree: s, p.Entry, p.Path))), p => (p.Subtree.SiteId, p.Subtree.Locale, p.Path),
            // As the pages below a mount and the tree pages beside them move with the mount page.
            (anchor, p) => !(anchor.Moves && FutureState.Rewrite(p.Path, p.Subtree.To, p.Subtree.From) == Before(anchor, p.Path)));
        foreach (var (anchor, moved) in pages)
        {
            foreach (var (entry, rest) in await state.Context.Content.FindAnchoredAtAsync(anchor.Id, moved.Keys, ct).ConfigureAwait(false))
            {
                if (!state.Entries.ContainsKey(entry))
                {
                    var page = moved[rest];
                    throw Taken(new RouteRow(page.Subtree.SiteId, page.Subtree.Locale, page.Subtree.From, page.Subtree.Root, RouteRow.Canonical, default), page.Subtree.To, page.Path, page.Entry, entry);
                }
            }
        }

        static string Before(Placed anchor, string path) => RouteRow.Join(anchor.Anchor.Path, RouteRow.RelativeTo(anchor.Path, path));
    }

    /// <summary>The items whose path is below an anchor, by that anchor and their rest below it.</summary>
    private static Dictionary<Placed, Dictionary<string, T>> Under<T>(ILookup<(string, string, string), Placed> at, IEnumerable<T> items, Func<T, (string Site, string Locale, string Path)> place,
        Func<Placed, T, bool> matters)
    {
        var under = new Dictionary<Placed, Dictionary<string, T>>();
        foreach (var item in at.Count == 0 ? [] : items)
        {
            var (site, locale, path) = place(item);
            foreach (var above in RoutePaths.Prefixes(path).Where(p => p != path))
            {
                foreach (var anchor in at[(site, locale, above)].Where(a => matters(a, item)))
                {
                    if (!under.TryGetValue(anchor, out var rests))
                    {
                        under[anchor] = rests = new Dictionary<string, T>(StringComparer.Ordinal);
                    }
                    rests[RouteRow.RelativeTo(above, path)] = item;
                }
            }
        }
        return under;
    }

    private static string[] AtAndAbove(string path) => RoutePaths.Prefixes(RouteRow.Join(path, "-"));

    /// <summary>The way from a path to one at or below it, as <see cref="AnchorPair.Below"/> has it; null when it isn't.</summary>
    private static string? Below(string upper, string lower) =>
        upper == lower ? "" : lower.StartsWith(upper == "/" ? upper : upper + "/", StringComparison.Ordinal) ? RouteRow.RelativeTo(upper, lower) + "/" : null;

    /// <summary>The refusal of a move, which brings one page to the URL of another.</summary>
    public static ProblemException Taken(RouteRow moved, string to, string path, Guid entry, Guid holder) =>
        Routing.RouteTaken(new RouteRow(moved.SiteId, moved.Locale, path, entry, RouteRow.Canonical, default), holder, entry,
            $"Moving the pages below '{moved.Path}' to '{to}' in '{moved.SiteId}' ({moved.Locale}) would give entry '{entry}' the path '{path}', which belongs to entry '{holder}'.",
            "Change the slug of one of the two entries, or choose another path to move to.", "/sys/url");
}
