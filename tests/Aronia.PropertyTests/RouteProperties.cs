using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using CsCheck;
using Aronia.TestStorage;
using Aronia.Content;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.PropertyTests;

/// <summary>A step of a generated program over a small tree of pages and a collection mounted under one of them.</summary>
public abstract record RouteCommand;

/// <summary>Creates a page under page <c>Parent</c> (or the root when there is none yet) with a slug, and publishes it.</summary>
public sealed record AddPage(int Parent, int Slug) : RouteCommand;

/// <summary>Changes a page's slug and publishes it (now, or in a changeset published right after).</summary>
public sealed record Rename(int Page, int Slug, bool InChangeset) : RouteCommand;

/// <summary>entries.move: a new parent (now, or recorded in a changeset published right after).</summary>
public sealed record MovePage(int Page, int Parent, bool InChangeset) : RouteCommand;

/// <summary>Unpublishes a page (refused while it has live children or mounted stories).</summary>
public sealed record UnpublishPage(int Page) : RouteCommand;

/// <summary>Publishes the page again.</summary>
public sealed record RepublishPage(int Page) : RouteCommand;

/// <summary>
/// Deletes a page (now, or recorded in a changeset published right after; refused while it has live children, mounted
/// stories or the settings' reference).
/// </summary>
public sealed record DeletePage(int Page, bool InChangeset) : RouteCommand;

/// <summary>Restores a deleted page (now, or recorded in a changeset published right after) and publishes it again.</summary>
public sealed record RestorePage(int Page, bool InChangeset) : RouteCommand;

/// <summary>Points the site settings' news page (the stories' mount) at a page.</summary>
public sealed record Mount(int Page) : RouteCommand;

/// <summary>How a layer stops drafting what gave it a mount of its own (or doesn't).</summary>
public enum Dropping { Keep, Discard, Undo, InChangeset }

/// <summary>
/// Points the settings' news page at a page in a draft only, which a drafted story then hangs off, and drops the draft:
/// discarded, undone, or made in a changeset and removed from it. Kept, it stays until the next <see cref="Mount"/>. A null
/// page clears the news page in the draft: the stories below the published mount have no address in that layer.
/// </summary>
public sealed record DraftMount(int? Page, Dropping Dropping) : RouteCommand;

/// <summary>
/// Creates an unpublished page beside the settings' news page, with its slug, and points the settings to it in a draft only:
/// the layer has a mount of its own at the path the published one has (#292). It is dropped as above.
/// </summary>
public sealed record DraftMountTwin(Dropping Dropping) : RouteCommand;

/// <summary>Changes a page's slug in a draft only (a mount below it moves in the layer), and drops the draft in one of the ways above.</summary>
public sealed record DraftRename(int Page, int Slug, Dropping Dropping) : RouteCommand;

/// <summary>Creates and publishes a story below the mount.</summary>
public sealed record AddStory(int Slug) : RouteCommand;

/// <summary>Gives a story an nb variant with a slug of its own (or renames the one it has).</summary>
public sealed record PublishStoryNb(int Story, int Slug, bool InChangeset) : RouteCommand;

/// <summary>Renames a story's en variant and publishes it (now, or in a changeset published right after).</summary>
public sealed record RenameStory(int Story, int Slug, bool InChangeset) : RouteCommand;

/// <summary>Renames an article's en variant and publishes it (now, or in a changeset published right after).</summary>
public sealed record RenameArticle(int Article, int Slug, bool InChangeset) : RouteCommand;

/// <summary>Which shared path a changeset renames together.</summary>
public enum SharedRename
{
    /// <summary>The tree's canonical nb article and the en-only fallback article hidden behind it.</summary>
    Articles,
    /// <summary>The mount's canonical nb story and the en-only fallback story hidden behind it.</summary>
    Stories,
    /// <summary>The section over the tree's fallback article, renamed together with that fallback article.</summary>
    SectionAndFallback,
    /// <summary>The mount page renamed together with the hidden fallback story (or in two publishes).</summary>
    MountAndStory,
    /// <summary>A reference-prefix category renamed together with the hidden fallback story (or in two publishes).</summary>
    CategoryAndStory,
}

/// <summary>
/// One changeset renames both pages that share an address (or the section, mount or reference prefix and the hidden
/// fallback under it) and publishes it (or, with <c>Together</c> false, does the two renames in two publishes): the old
/// address belongs to the page that was served there before the publish.
/// </summary>
public sealed record RenameShared(SharedRename Kind, int CanonicalSlug, int FallbackSlug, int SectionSlug, bool Together = true, int Index = 0) : RouteCommand;

/// <summary>Creates and publishes a localized category with en and nb slugs for a reference-prefix fallback program.</summary>
public sealed record AddPrefixCategory(int Slug, int NbSlug) : RouteCommand;

/// <summary>Creates and publishes a story below a category's reference prefix (fields the route's category reference needs).</summary>
public sealed record AddPrefixedStory(int Category, int Slug) : RouteCommand;

/// <summary>Creates a page that isn't published under a page, after a sibling when <c>After</c> names a page (else last).</summary>
public sealed record AddDraftPage(int Parent, int Slug, int After) : RouteCommand;

/// <summary>Moves a page right before or after another (published or not), now or in a changeset published right after.</summary>
public sealed record PlacePage(int Page, int Next, bool Before, bool InChangeset) : RouteCommand;

/// <summary>Creates and publishes a localized article (en) under a page: its invariant part stays published when its last locale is unpublished.</summary>
public sealed record AddArticle(int Parent, int Slug) : RouteCommand;

/// <summary>Unpublishes a page's en variant (a typed refusal for a page without variants): an article leaves the live tree but keeps its place.</summary>
public sealed record UnpublishLocale(int Page) : RouteCommand;

/// <summary>
/// Changes a page's invariant field in the shared draft and sets it back: the draft changes nothing again (an edit
/// undone, as autosave sees it), so a published part's shared draft goes; the page's place stays (M14-A4). With
/// <c>TakeDown</c>, its last locale is unpublished first; so for the next two.
/// </summary>
public sealed record RevertEdit(int Page, bool TakeDown) : RouteCommand;

/// <summary>Changes a page's invariant field in the shared draft, then discards the shared draft (drafts.discard); the page's place stays.</summary>
public sealed record DiscardEdit(int Page, bool TakeDown) : RouteCommand;

/// <summary>
/// A changeset changes a page's invariant field and publishes: the shared draft is rebased after it (an empty one goes);
/// an unplaced page keeps its place, and a never-published page is placed where the shared draft's tree showed it.
/// </summary>
public sealed record ChangesetEdit(int Page, bool TakeDown) : RouteCommand;

/// <summary>
/// Gives an article an nb variant with a slug of its own (or renames the one it has), published now or in a changeset:
/// on a site with a host per locale both locales then have pages at the same paths ("/" first).
/// </summary>
public sealed record PublishNb(int Page, int Slug, bool InChangeset) : RouteCommand;

/// <summary>Unpublishes an article's nb variant: nb serves it from en's content again, at nb's fallback route.</summary>
public sealed record UnpublishNb(int Page) : RouteCommand;

/// <summary>
/// Sets a page's own visibility (M20-A) from a small pool, now or recorded in a changeset published right after: its
/// subtree's effective visibility follows, and widening goes through the dry run's confirm token.
/// </summary>
public sealed record SetVisibility(int Page, int Value, bool InChangeset) : RouteCommand;

/// <summary>
/// Renames a page in the open changeset, which stays open: the pages below it that it doesn't draft get routes derived
/// there, and the ones it drafts follow it (#195). The next commands below act on the same changeset until it is published.
/// </summary>
public sealed record PendingRename(int Page, int Slug) : RouteCommand;

/// <summary>Drafts a page's summary (slot 0) or heading (other slots) in a changeset slot kept open across rounds.</summary>
public sealed record DraftInLayer(int Layer, int Page, int Slug, bool Rename) : RouteCommand;

/// <summary>Publishes the open changeset in a slot (if any); the next <see cref="DraftInLayer"/> opens a new one.</summary>
public sealed record PublishLayer(int Layer) : RouteCommand;

/// <summary>Creates a page in the open changeset, under a page or (with <c>UnderPending</c>) under one created there.</summary>
public sealed record PendingAdd(int Parent, int Slug, bool UnderPending) : RouteCommand;

/// <summary>
/// Moves a page under another in the open changeset. The runner predicts <c>treeCycle</c> from the tree as the changeset has
/// it: its own moves and creates, then the shared draft's places and the published tree (#211).
/// </summary>
public sealed record PendingMove(int Page, int Parent) : RouteCommand;

/// <summary>
/// Moves a page under itself or one of its descendants as the open changeset has the tree (one the changeset's moves put
/// there, on purpose): always refused with <c>treeCycle</c> (#211).
/// </summary>
public sealed record PendingLoop(int Page, int Below) : RouteCommand;

/// <summary>
/// Puts a page under a parent created in the open changeset before or after one of its siblings there, creating such a
/// parent with two pages under it first when there is none: it always takes effect, and the changeset's tree shows it (#755).
/// </summary>
public sealed record PendingReorder(int Page, int Next, bool Before) : RouteCommand;

/// <summary>Changes a page's heading in the open changeset: it is drafted there without moving.</summary>
public sealed record PendingEdit(int Page) : RouteCommand;

/// <summary>Takes a page (with <c>Created</c>, one created there) out of the open changeset.</summary>
public sealed record PendingRemove(int Page, bool Created) : RouteCommand;

/// <summary>Publishes the open changeset (or, with <c>Abandon</c>, abandons it); the next command above opens another.</summary>
public sealed record PendingClose(bool Abandon) : RouteCommand;

/// <summary>
/// entries.move by a person whose editor grant is limited to the subtree of the section page (grant limits, M21-A): now,
/// or recorded in a changeset they then publish. The runner predicts the refusal from where both ends are in the tree.
/// </summary>
public sealed record LimitedMove(int Page, int Parent, bool InChangeset) : RouteCommand;

/// <summary>
/// Publishes a manual redirect (301, 302 or 410) from a path or prefix, with upper case in its from or its target (or
/// neither): a page, another such redirect path, or one below its own prefix in the other letter case. A target page that
/// is later unpublished exercises a chain that must end gone or missing rather than loop.
/// </summary>
public sealed record ManualRedirect(int From, int To, bool UpperFrom, bool UpperTarget, bool Prefix, bool ToPage, int Status, bool BelowPrefix) : RouteCommand;

public static class RoutePrograms
{
    /// <summary>A small slug pool, so collisions, swaps and returns to an old path all happen; underscores, repeated hyphens and a pair only an SQL wildcard could confuse are in it.</summary>
    public static readonly string[] Slugs = ["a", "b", "c", "news", "a_b", "axb", "a--b"];

    /// <summary>Own visibilities a program sets: the test model's groups, alone and together, signedIn and public.</summary>
    public static readonly string[][] Visibilities = [["public"], ["signedIn"], ["members"], ["staff"], ["members", "staff"]];

    private static readonly Gen<int> Page = Gen.Int[0, 6];
    private static readonly Gen<int> Slug = Gen.Int[0, Slugs.Length - 1];

    private static readonly Gen<Dropping> Dropped = Gen.OneOfConst(Dropping.Keep, Dropping.Discard, Dropping.Undo, Dropping.InChangeset);

    /// <summary>A drafted mount kept more often than dropped, so stories publish below a mount a layer moves or clears.</summary>
    private static readonly Gen<Dropping> Kept = Gen.Frequency((3, Gen.Const(Dropping.Keep)), (1, Dropped));

    private static readonly (int, IGen<RouteCommand>)[] Commands =
    [
        (4, Gen.Select(Page, Slug, (p, s) => (RouteCommand)new AddPage(p, s))),
        (4, Gen.Select(Page, Slug, Gen.Bool, (p, s, c) => (RouteCommand)new Rename(p, s, c))),
        (4, Gen.Select(Page, Page, Gen.Bool, (p, q, c) => (RouteCommand)new MovePage(p, q, c))),
        (1, Page.Select(p => (RouteCommand)new UnpublishPage(p))),
        (1, Page.Select(p => (RouteCommand)new RepublishPage(p))),
        (1, Gen.Select(Page, Gen.Bool, (p, c) => (RouteCommand)new DeletePage(p, c))),
        (1, Gen.Select(Page, Gen.Bool, (p, c) => (RouteCommand)new RestorePage(p, c))),
        (2, Page.Select(p => (RouteCommand)new Mount(p))),
        (3, Slug.Select(s => (RouteCommand)new AddStory(s))),
        (4, Gen.Select(Gen.Int[-1, 6], Kept, (p, d) => (RouteCommand)new DraftMount(p < 0 ? null : p, d))),
        (2, Kept.Select(d => (RouteCommand)new DraftMountTwin(d))),
        (2, Gen.Select(Page, Slug, Dropped, (p, s, d) => (RouteCommand)new DraftRename(p, s, d))),
        (3, Gen.Select(Page, Slug, Gen.Int[-1, 6], (p, s, a) => (RouteCommand)new AddDraftPage(p, s, a))),
        (4, Gen.Select(Page, Page, Gen.Bool, Gen.Bool, (p, n, b, c) => (RouteCommand)new PlacePage(p, n, b, c))),
        (3, Gen.Select(Page, Slug, (p, s) => (RouteCommand)new AddArticle(p, s))),
        (2, Page.Select(p => (RouteCommand)new UnpublishLocale(p))),
        (2, Gen.Select(Page, Gen.Bool, (p, d) => (RouteCommand)new RevertEdit(p, d))),
        (2, Gen.Select(Page, Gen.Bool, (p, d) => (RouteCommand)new DiscardEdit(p, d))),
        (2, Gen.Select(Page, Gen.Bool, (p, d) => (RouteCommand)new ChangesetEdit(p, d))),
        (3, Gen.Select(Page, Gen.Int[0, Visibilities.Length - 1], Gen.Bool, (p, v, c) => (RouteCommand)new SetVisibility(p, v, c))),
        (3, Gen.Select(Slug, Slug, Gen.Bool, Gen.Bool, Gen.Bool, Gen.Bool, Gen.Int[0, 2], Gen.Bool,
            (f, t, uf, ut, p, page, k, below) => (RouteCommand)new ManualRedirect(f, t, uf, ut, p, page, k switch { 0 => 301, 1 => 302, _ => 410 }, below))),
    ];

    /// <summary>Commands on a changeset that stays open across steps, so its derived routes meet everything else (#195).</summary>
    private static readonly (int, IGen<RouteCommand>)[] Pending =
    [
        (3, Gen.Select(Page, Slug, (p, s) => (RouteCommand)new PendingRename(p, s))),
        (3, Gen.Select(Page, Slug, Gen.Bool, (p, s, u) => (RouteCommand)new PendingAdd(p, s, u))),
        (2, Gen.Select(Page, Page, (p, q) => (RouteCommand)new PendingMove(p, q))),
        (1, Gen.Select(Page, Page, (p, q) => (RouteCommand)new PendingLoop(p, q))),
        (2, Gen.Select(Page, Page, Gen.Bool, (p, q, b) => (RouteCommand)new PendingReorder(p, q, b))),
        (2, Page.Select(p => (RouteCommand)new PendingEdit(p))),
        (2, Gen.Select(Page, Gen.Bool, (p, c) => (RouteCommand)new PendingRemove(p, c))),
        (1, Gen.Bool.Select(a => (RouteCommand)new PendingClose(a))),
    ];

    public static readonly Gen<RouteCommand> Command = Gen.Frequency(Commands);

    public static readonly Gen<RouteCommand[]> Program = Gen.Frequency([.. Commands, .. Pending]).Array[1, 16];

    /// <summary>A site with two locales: the commands above, and nb variants published, renamed, moved (with their page) and unpublished.</summary>
    public static readonly Gen<RouteCommand[]> TwoLocaleProgram = Gen.Frequency(
    [
        .. Commands,
        .. Pending,
        (8, Gen.Select(Page, Slug, Gen.Bool, (p, s, c) => (RouteCommand)new PublishNb(p, s, c))),
        (3, Gen.Select(Page, Slug, (p, s) => (RouteCommand)new AddArticle(p, s))),
        (2, Page.Select(p => (RouteCommand)new UnpublishNb(p))),
        // Pages above pages live only in en get nb variants renamed, and sections above fallback pages move, more often.
        (8, Gen.Select(Page, Slug, Gen.Bool, (p, s, c) => (RouteCommand)new PublishNb(p, s, c))),
        (6, Gen.Select(Page, Slug, Gen.Bool, (p, s, c) => (RouteCommand)new Rename(p, s, c))),
        (5, Gen.Select(Page, Slug, (p, s) => (RouteCommand)new AddArticle(p, s))),
        (4, Gen.Select(Page, Page, Gen.Bool, (p, q, c) => (RouteCommand)new MovePage(p, q, c))),
        (3, Slug.Select(s => (RouteCommand)new AddStory(s))),
        (3, Page.Select(p => (RouteCommand)new Mount(p))),
    ]).Array[1, 18];

    /// <summary>
    /// Programs that first put fallback pages below a section, a mount and an nb variant of an article (a page live only
    /// in en hangs below it), then rename the nb variant and move the section and mount: every old fallback address must
    /// lead to the page's current address (#480), on a two- or three-locale site in canonical or redirect fallback mode.
    /// </summary>
    public static readonly Gen<RouteCommand[]> FallbackProgram = Gen.Select(
        Gen.Int[0, Slugs.Length - 1], Gen.Int[0, Slugs.Length - 1], Gen.Int[0, 3],
        Gen.Frequency(
        [
            (4, Gen.Select(Page, Slug, (p, s) => (RouteCommand)new Rename(p, s, false))),
            (3, Gen.Select(Page, Slug, Gen.Bool, (p, s, c) => (RouteCommand)new PublishNb(p, s, c))),
            (3, Gen.Select(Page, Slug, Gen.Bool, (p, s, c) => (RouteCommand)new PublishStoryNb(p, s, c))),
            (3, Gen.Select(Page, Slug, Gen.Bool, (p, s, c) => (RouteCommand)new RenameStory(p, s, c))),
            (3, Gen.Select(Page, Slug, Gen.Bool, (p, s, c) => (RouteCommand)new RenameArticle(p, s, c))),
            (3, Gen.Select(Slug, Slug, Slug, (c, f, s) => (RouteCommand)new RenameShared(SharedRename.Articles, c, f, s))),
            (3, Gen.Select(Slug, Slug, Slug, (c, f, s) => (RouteCommand)new RenameShared(SharedRename.Stories, c, f, s))),
            (3, Gen.Select(Slug, Slug, Slug, (c, f, s) => (RouteCommand)new RenameShared(SharedRename.SectionAndFallback, c, f, s))),
            (4, Gen.Select(Slug, Slug, Gen.Bool, (f, s, t) => (RouteCommand)new RenameShared(SharedRename.MountAndStory, 0, f, s, t))),
            (2, Gen.Select(Page, Slug, (p, s) => (RouteCommand)new AddArticle(p, s))),
            (2, Slug.Select(s => (RouteCommand)new AddStory(s))),
            (2, Gen.Select(Page, Page, Gen.Bool, (p, q, c) => (RouteCommand)new MovePage(p, q, c))),
            (2, Page.Select(p => (RouteCommand)new Mount(p))),
            (2, Page.Select(p => (RouteCommand)new UnpublishNb(p))),
            (1, Page.Select(p => (RouteCommand)new UnpublishPage(p))),
            (1, Page.Select(p => (RouteCommand)new RepublishPage(p))),
            (1, Gen.Select(Page, Slug, Gen.Bool, (p, s, c) => (RouteCommand)new Rename(p, s, c))),
        ]).Array[1, 2],
        (section, shared, sharedKind, tail) =>
        {
            static int Next(int slug, int by) => (slug + by) % Slugs.Length;
            var (other, moved, sharedNy, storyNy, fb, fbNew, sharedAfter, sharedAfter2) =
                (Next(shared, 1), Next(section, 1), Next(shared, 2), Next(shared, 3), Next(shared, 4), Next(shared, 5), Next(shared, 6), Next(shared, 4));
            return (RouteCommand[])
            [
                new AddPage(0, section),
                new AddArticle(1, shared),
                new AddArticle(1, other),
                new PublishNb(1, shared, false),
                new Mount(1),
                new AddStory(shared),
                new AddStory(other),
                new PublishStoryNb(1, shared, false),
                new AddStory(fb),
                new Rename(1, moved, false),
                new PublishNb(1, sharedNy, false),
                // An en-only article hidden behind the article whose nb slug is sharedNy.
                new AddArticle(1, sharedNy),
                new PublishStoryNb(1, storyNy, false),
                new RenameStory(2, fbNew, false),
                // An en-only story hidden behind the story whose nb slug is storyNy.
                new AddStory(storyNy),
                // Every program renames a shared pair (or its section and the hidden fallback) in one changeset.
                new RenameShared((SharedRename)sharedKind, sharedAfter, sharedAfter2, Next(section, 2)),
                .. tail,
            ];
        });

    /// <summary>
    /// Programs over stories below a category's reference prefix: rename the category and the hidden fallback story
    /// together in one changeset and in two publishes, plus weighted further renames and variants.
    /// </summary>
    public static readonly Gen<RouteCommand[]> PrefixFallbackProgram = Gen.Select(
        Gen.Int[0, Slugs.Length - 1],
        Gen.Frequency(
        [
            (4, Gen.Select(Slug, Slug, Gen.Bool, Gen.Int[0, 1], (f, s, t, i) => (RouteCommand)new RenameShared(SharedRename.CategoryAndStory, 0, f, s, t, i))),
            (3, Gen.Select(Page, Slug, Gen.Bool, (p, s, c) => (RouteCommand)new PublishStoryNb(p, s, c))),
            (3, Gen.Select(Page, Slug, Gen.Bool, (p, s, c) => (RouteCommand)new RenameStory(p, s, c))),
            (2, Gen.Select(Gen.Int[0, 1], Slug, (c, s) => (RouteCommand)new AddPrefixedStory(c, s))),
        ]).Array[1, 2],
        (baseSlug, tail) =>
        {
            static int Next(int slug, int by) => (slug + by) % Slugs.Length;
            var (f0, c0, f1, c1) = (Next(baseSlug, 2), Next(baseSlug, 3), Next(baseSlug, 6), baseSlug);
            return (RouteCommand[])
            [
                new AddPrefixCategory(baseSlug, Next(baseSlug, 1)),
                new AddPrefixedStory(0, f0),
                new AddPrefixedStory(0, c0),
                new PublishStoryNb(1, f0, false),
                new AddPrefixCategory(Next(baseSlug, 4), Next(baseSlug, 5)),
                new AddPrefixedStory(1, f1),
                new AddPrefixedStory(1, c1),
                new PublishStoryNb(3, f1, false),
                // Pair 0: the category and its hidden story in one changeset.
                new RenameShared(SharedRename.CategoryAndStory, 0, Next(baseSlug, 5), Next(baseSlug, 4), true, 0),
                // Pair 1: the same in two publishes.
                new RenameShared(SharedRename.CategoryAndStory, 0, Next(baseSlug, 2), Next(baseSlug, 6), false, 1),
                .. tail,
            ];
        });

    /// <summary>
    /// Mostly the open changeset's commands, among the published and shared-draft writes that change the paths above its pages:
    /// a run of the default length meets a layer's routes going stale (#195), where <see cref="Program"/> needs hundreds.
    /// </summary>
    public static readonly Gen<RouteCommand[]> LayerProgram = Gen.Frequency(
    [
        .. Pending.Select(p => (p.Item1 * 4, p.Item2)),
        (4, Gen.Select(Page, Slug, (p, s) => (RouteCommand)new AddPage(p, s))),
        (4, Gen.Select(Page, Slug, Gen.Bool, (p, s, c) => (RouteCommand)new Rename(p, s, c))),
        (4, Gen.Select(Page, Page, Gen.Bool, (p, q, c) => (RouteCommand)new MovePage(p, q, c))),
        (2, Page.Select(p => (RouteCommand)new UnpublishPage(p))),
        (2, Page.Select(p => (RouteCommand)new RepublishPage(p))),
        (2, Gen.Select(Page, Slug, Dropped, (p, s, d) => (RouteCommand)new DraftRename(p, s, d))),
        (2, Gen.Select(Page, Gen.Bool, (p, d) => (RouteCommand)new RevertEdit(p, d))),
        (2, Gen.Select(Page, Gen.Bool, (p, d) => (RouteCommand)new DiscardEdit(p, d))),
        (2, Gen.Select(Page, Gen.Bool, (p, d) => (RouteCommand)new ChangesetEdit(p, d))),
        (2, Page.Select(p => (RouteCommand)new UnpublishLocale(p))),
    ]).Array[6, 20];

    /// <summary>The commands above with moves by a person limited to the section's subtree, into, out of and within it.</summary>
    public static readonly Gen<RouteCommand[]> LimitedProgram = Gen.Frequency(
    [
        .. Commands,
        (8, Gen.Select(Page, Page, Gen.Bool, (p, q, c) => (RouteCommand)new LimitedMove(p, q, c))),
    ]).Array[1, 16];

    /// <summary>Rounds of two to four commands that run at the same time.</summary>
    public static readonly Gen<RouteCommand[][]> Rounds = Command.Array[2, 4].Array[1, 6];

    /// <summary>The section's first slug, its new slug, the page's slug, and whether the publish starts first.</summary>
    public static readonly Gen<(int Section, int Renamed, int Page, bool PublishFirst)> LayerRace = Gen.Select(
        Slug, Gen.Int[1, Slugs.Length - 1], Slug, Gen.Bool,
        (section, shift, page, publishFirst) => (section, (section + shift) % Slugs.Length, page, publishFirst));
}

/// <summary>
/// Random programs of page creation (published, or as drafts placed among their siblings), renames, moves (now and in
/// changesets; to a parent, or before or after a sibling, published or not), unpublishes, deletes and restores (now and
/// in changesets), publishes (a page that wasn't placed takes the place the shared draft's tree showed) and mount
/// changes never break
/// the route invariants: canonical paths are unique, every live page has exactly one canonical route per live locale
/// and it is the path its pattern gives (its parent's path and its slug, or its mount's path, year and slug), resolve
/// finds every live page at its path, and every redirect leads to a live page's current URL (or reports it gone).
/// </summary>
public sealed class RouteProperties
{
    private static long Iterations => long.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_ITERATIONS"), out var n) ? Math.Max(5, n / 2) : 12;

    [Fact]
    public async Task Moves_renames_and_mounts_keep_routes_unique_canonical_and_resolvable()
    {
        await Lanes.RunAsync(Iterations, programs => RoutePrograms.Program.SampleAsync(
            async program =>
            {
                await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>());
                await new RouteRunner(host).RunAsync(program);
            },
            seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
            iter: programs,
            threads: 1,
            print: program => string.Join("\n", program.Select((c, i) => $"{i}: {c}"))));
    }

    /// <summary>
    /// Programs weighted to the open changeset's writes: its pages' routes stay what its drafts imply while the pages above
    /// them are renamed, moved, published and taken down, and its own renames are undone, discarded or removed (#195).
    /// </summary>
    [Fact]
    public async Task Changeset_layers_keep_the_paths_their_drafts_imply()
    {
        // At least 60 programs (about 20 seconds): fewer let a stale layer route through on most runs.
        await Lanes.RunAsync(Math.Max(60, Iterations), programs => RoutePrograms.LayerProgram.SampleAsync(
            async program =>
            {
                await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>());
                await new RouteRunner(host).RunAsync(program);
            },
            seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
            iter: programs,
            threads: 1,
            print: program => string.Join("\n", program.Select((c, i) => $"{i}: {c}"))));
    }

    /// <summary>
    /// The same programs on a site with a host per locale, with nb variants published, renamed, moved and unpublished: no
    /// locale in its paths, so both locales have pages at "/" and may share any path; every invariant holds per locale
    /// (en-only pages are served in nb at nb's fallback routes).
    /// </summary>
    [Fact]
    public async Task Routes_hold_on_a_site_with_a_host_per_locale()
    {
        await Lanes.RunAsync(Math.Max(5, Iterations / 2), programs => RoutePrograms.TwoLocaleProgram.SampleAsync(
            async program =>
            {
                await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<HostsSite>());
                await new RouteRunner(host, "hosts").RunAsync(program);
            },
            seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
            iter: programs,
            threads: 1,
            print: program => string.Join("\n", program.Select((c, i) => $"{i}: {c}"))));
    }

    /// <summary>
    /// The same programs on a site in redirect fallback mode: its nb fallback routes answer redirects to en's content,
    /// and the fallback routes and redirects keep every invariant.
    /// </summary>
    [Fact]
    public async Task Routes_hold_on_a_site_in_redirect_mode()
    {
        await Lanes.RunAsync(Math.Max(5, Iterations / 2), programs => RoutePrograms.TwoLocaleProgram.SampleAsync(
            async program =>
            {
                await using var host = await AroniaTestHost.StartAsync<FallbackPropertyModel>(cms => cms.AddSite<FallbackRedirectSite>());
                await new RouteRunner(host, "fallbackredirect").RunAsync(program);
            },
            seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
            iter: programs,
            threads: 1,
            print: program => string.Join("\n", program.Select((c, i) => $"{i}: {c}"))));
    }

    /// <summary>
    /// A fallback page's old addresses lead to the page after its section and mount move and after it gets or loses its
    /// own nb variant, in a three-locale chain (nn -> nb -> en, nb -> en) where fallback routes serve content canonically.
    /// </summary>
    [Fact]
    public async Task Fallback_addresses_lead_to_the_page_on_a_three_locale_chain()
    {
        await Lanes.RunAsync(Math.Max(5, Iterations / 2), programs => RoutePrograms.FallbackProgram.SampleAsync(
            async program =>
            {
                await using var host = await AroniaTestHost.StartAsync<FallbackPropertyModel>(cms => cms.AddSite<FallbackChainSite>());
                await new RouteRunner(host, "fallbackchain", locales: ["en", "nb", "nn"]).RunAsync(program);
            },
            seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
            iter: programs,
            threads: 1,
            print: program => string.Join("\n", program.Select((c, i) => $"{i}: {c}"))));
    }

    /// <summary>The same old fallback addresses in redirect fallback mode, where they redirect before the fallback does.</summary>
    [Fact]
    public async Task Fallback_addresses_lead_to_the_page_in_redirect_mode()
    {
        await Lanes.RunAsync(Math.Max(5, Iterations / 2), programs => RoutePrograms.FallbackProgram.SampleAsync(
            async program =>
            {
                await using var host = await AroniaTestHost.StartAsync<FallbackPropertyModel>(cms => cms.AddSite<FallbackRedirectSite>());
                await new RouteRunner(host, "fallbackredirect").RunAsync(program);
            },
            seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
            iter: programs,
            threads: 1,
            print: program => string.Join("\n", program.Select((c, i) => $"{i}: {c}"))));
    }

    /// <summary>A category's reference prefix and the hidden fallback story below it, renamed together in one changeset and in two publishes.</summary>
    [Fact]
    public async Task Prefix_fallback_addresses_lead_to_the_page()
    {
        await Lanes.RunAsync(Math.Max(5, Iterations / 2), programs => RoutePrograms.PrefixFallbackProgram.SampleAsync(
            async program =>
            {
                await using var host = await AroniaTestHost.StartAsync<PrefixFallbackPropertyModel>(cms => cms.AddSite<PrefixFallbackSite>());
                await new RouteRunner(host, "prefixfallback", locales: ["en", "nb"]).RunAsync(program);
            },
            seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
            iter: programs,
            threads: 1,
            print: program => string.Join("\n", program.Select((c, i) => $"{i}: {c}"))));
    }

    /// <summary>The narrowed program CsCheck found at af974f1db; a younger fallback must not cover an older one's old address.</summary>
    [Fact]
    public async Task Fallback_addresses_keep_the_served_page_for_the_shared_path_seed_5_YdpGL_USl2()
    {
        RouteCommand[] program =
        [
            new AddPage(0, 0), new AddArticle(1, 0), new AddArticle(1, 1), new PublishNb(1, 0, false), new Mount(1),
            new AddStory(0), new AddStory(1), new PublishStoryNb(1, 0, false), new AddStory(4), new Rename(1, 1, false),
            new PublishNb(1, 2, false), new AddArticle(1, 2), new PublishStoryNb(1, 3, false), new RenameStory(2, 5, false),
            new AddStory(3), new RenameShared(SharedRename.SectionAndFallback, 6, 4, 2), new PublishStoryNb(1, 5, true),
            new RenameShared(SharedRename.SectionAndFallback, 5, 3, 6),
        ];
        await using var host = await AroniaTestHost.StartAsync<FallbackPropertyModel>(cms => cms.AddSite<FallbackChainSite>());
        await new RouteRunner(host, "fallbackchain", locales: ["en", "nb", "nn"]).RunAsync(program);
    }

    /// <summary>
    /// The same programs with moves by a person whose grant covers only the section page's subtree (grant limits, M21-A):
    /// a move whose page or new parent is outside the subtree, now or in a changeset, never takes effect and, when refused
    /// for that, is refused with missingPermission; a move inside it is never refused for the limits, nor is publishing the
    /// changeset that holds it.
    /// </summary>
    [Fact]
    public async Task Moves_by_a_person_limited_to_a_subtree_stay_inside_it()
    {
        await Lanes.RunAsync(Iterations, programs => RoutePrograms.LimitedProgram.SampleAsync(
            async program =>
            {
                await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>(), configuration: new Dictionary<string, string?>
                {
                    [$"Aronia:Access:Grants:{RouteRunner.Mover}:Roles:0"] = "viewer",
                });
                await new RouteRunner(host, limitedMover: true).RunAsync(program);
            },
            seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
            iter: programs,
            threads: 1,
            print: program => string.Join("\n", program.Select((c, i) => $"{i}: {c}"))));
    }

    /// <summary>
    /// The settings, never published, point to a page nobody published, whose draft is discarded: the page is left without a slug,
    /// and so without an address. The layer has no mount then, and no row for one, since no published mount is there to hide (#471).
    /// </summary>
    [Fact]
    public async Task A_drafted_mount_whose_page_loses_its_address_leaves_no_row_where_none_is_published()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>());
        await new RouteRunner(host).RunAsync([new AddDraftPage(0, 1, -1), new Mount(1), new DiscardEdit(1, TakeDown: false)]);
    }

    /// <summary>
    /// A mounted page moved under a page another open changeset renamed: the derived route that moves the mount page's
    /// path in that layer moves the layer's own mount row with it (#573).
    /// </summary>
    [Fact]
    public async Task A_mount_moved_under_a_page_renamed_in_the_same_program_keeps_its_row()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>());
        await new RouteRunner(host).RunAsync([
            new AddPage(5, 3), new Mount(1), new AddArticle(6, 5), new Rename(2, 3, InChangeset: true), new MovePage(1, 5, InChangeset: true),
        ]);
    }

    [Fact]
    public async Task A_manual_prefix_redirect_below_its_prefix_in_another_case_ends()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>());
        await new RouteRunner(host).RunAsync([new ManualRedirect(0, 1, false, false, Prefix: true, ToPage: false, Status: 301, BelowPrefix: true)]);
    }
}

/// <summary>Runs a route program against a host of its own and checks the invariants after every step.</summary>
public sealed class RouteRunner(AroniaTestHost host, string site = "main", bool limitedMover = false, string[]? locales = null)
{
    /// <summary>The person limited to the section's subtree (reading everywhere from configuration; the limited grant is stored).</summary>
    public const string Mover = "mover@example.com";

    private HttpClient? _mover;
    private Guid _section;

    /// <summary>The site's locales: the invariants are checked in each.</summary>
    private readonly string[] _locales = locales ?? (site == "main" ? ["en"] : ["en", "nb"]);

    // On the prefix-fallback site, stories hang below a category reference prefix rather than a mount page.
    private readonly bool _prefixStories = site == "prefixfallback";

    private readonly List<Guid> _pages = [];
    private Guid? _settings;

    // Rounds run commands at once: a publish's siblings may move while it runs, so its place isn't compared there.
    private bool _concurrent;

    // The effective visibility each entry had at the last check it was live at.
    private readonly Dictionary<Guid, string> _lastVisibility = [];

    // The page served at each locale's address at the last check, canonical routes and served fallback routes: an address
    // that stops serving it leads to the page now.
    private readonly Dictionary<(string Locale, string Path), Guid> _servedBefore = [];

    public async Task RunAsync(IReadOnlyList<RouteCommand> program)
    {
        await CreateReaderAsync();
        await CreateAuthorAsync();
        var root = await CreatePageAsync("home", null);
        _pages.Add(root!.Value);
        if (limitedMover)
        {
            _section = (await CreatePageAsync("section", root))!.Value;
            _pages.Add(_section);
            // The host has no built-in users (nor email): the user row is made here, and users.setRoles stores the limited grant.
            await using (var connection = await TestDb.OpenAsync(host.ConnectionString))
            {
                await using var insert = connection.Command("INSERT INTO aronia.users (id, name, created_at) VALUES ($1, 'Mover', now())");
                insert.Bind(Mover);
                await insert.ExecuteNonQueryAsync();
            }
            var (granted, json) = await SendAsync(HttpMethod.Put, $"users/{Mover}/roles", new JsonObject
            {
                ["roles"] = new JsonArray(),
                ["grants"] = new JsonArray(new JsonObject { ["role"] = "editor", ["site"] = site, ["subtree"] = _section.ToString() }),
            });
            Expect(granted == HttpStatusCode.OK, $"granting the mover: {json}");
            _mover = host.CreateAuthoringClient(await Aronia.AspNetCore.AroniaBootstrap.IssueUserTokenAsync(host.Services, Mover, "Mover",
                ["content:read", "content:write", "content:publish"], CancellationToken.None));
        }
        await CheckAsync();
        for (var step = 0; step < program.Count; step++)
        {
            try
            {
                host.Clock.Advance(TimeSpan.FromSeconds(1));
                await ExecuteAsync(program[step]);
                await CheckAsync();
            }
            catch (Exception ex) when (ex is not PropertyFailure)
            {
                throw new PropertyFailure($"Step {step} ({program[step]}) failed: {ex.Message}", ex);
            }
        }
    }

    private readonly Lock _gate = new();

    private readonly List<Guid> _articles = [];

    private readonly List<Guid> _stories = [];
    private readonly List<Guid> _categories = [];

    /// <summary>An article the program made (null before the first): the pages whose last locale a take-down unpublishes.</summary>
    private Guid? Article(int index)
    {
        lock (_gate)
        {
            return _articles.Count == 0 ? null : _articles[index % _articles.Count];
        }
    }

    /// <summary>A story the program made (null before the first).</summary>
    private Guid? Story(int index)
    {
        lock (_gate)
        {
            return _stories.Count == 0 ? null : _stories[index % _stories.Count];
        }
    }

    private Guid Page(int index)
    {
        lock (_gate)
        {
            return _pages[index % _pages.Count];
        }
    }

    /// <summary>
    /// Runs rounds of commands, each round's commands at the same time, and checks the invariants after every round:
    /// concurrent moves, renames, publishes and mount changes are serialised by the publish lock and never break them.
    /// <paramref name="setup"/> runs first, one command at a time, to leave drafts in changesets before the rounds.
    /// </summary>
    public async Task RunConcurrentAsync(IReadOnlyList<RouteCommand[]> rounds, IReadOnlyList<RouteCommand>? setup = null)
    {
        await CreateReaderAsync();
        await CreateAuthorAsync();
        var root = await CreatePageAsync("home", null);
        _pages.Add(root!.Value);
        if (setup is not null)
        {
            foreach (var command in setup)
            {
                await ExecuteAsync(command);
            }
            await CheckAsync();
        }
        _concurrent = true;
        for (var round = 0; round < rounds.Count; round++)
        {
            try
            {
                host.Clock.Advance(TimeSpan.FromSeconds(1));
                await Task.WhenAll(rounds[round].Select(c => ExecuteAsync(c)));
                await CheckAsync();
            }
            catch (Exception ex) when (ex is not PropertyFailure)
            {
                throw new PropertyFailure($"Round {round} ({string.Join("; ", rounds[round].Select(c => c.ToString()))}) failed: {ex.Message}", ex);
            }
        }
    }

    private async Task ExecuteAsync(RouteCommand command)
    {
        switch (command)
        {
            case AddPage(var parent, var slug):
                if (await CreatePageAsync(RoutePrograms.Slugs[slug], Page(parent)) is { } created)
                {
                    lock (_gate)
                    {
                        _pages.Add(created);
                    }
                }
                break;
            case Rename(var page, var slug, var inChangeset):
            {
                Guid? changeset = inChangeset ? await ChangesetAsync() : null;
                var body = new JsonObject { ["set"] = new JsonObject { ["slug"] = RoutePrograms.Slugs[slug] } };
                body[changeset is null ? "target" : "changeset"] = changeset?.ToString() ?? "shared";
                if (await SendAsync(HttpMethod.Patch, $"entries/{Page(page)}", body) is (HttpStatusCode.OK, _))
                {
                    await AllowedAsync(changeset is null ? $"entries/{Page(page)}/publish" : $"changesets/{changeset}/publish");
                }
                break;
            }
            case MovePage(var page, var parent, var inChangeset):
            {
                Guid? changeset = inChangeset ? await ChangesetAsync() : null;
                var body = new JsonObject { ["parent"] = Page(parent).ToString() };
                if (changeset is not null)
                {
                    body["changeset"] = changeset.ToString();
                }
                if (await MoveAsync(Page(page), body) && changeset is not null)
                {
                    await AllowedAsync($"changesets/{changeset}/publish");
                }
                break;
            }
            case AddDraftPage(var parent, var slug, var after):
            {
                var body = new JsonObject
                {
                    ["type"] = "landingPage", ["site"] = site, ["target"] = "shared", ["parent"] = Page(parent).ToString(),
                    ["fields"] = new JsonObject { ["slug"] = RoutePrograms.Slugs[slug], ["heading"] = "Draft", ["publishedOn"] = "2027-03-01" },
                };
                if (after >= 0)
                {
                    body["after"] = Page(after).ToString();
                }
                var (status, json) = await SendAsync(HttpMethod.Post, "entries", body);
                if (status == HttpStatusCode.Created)
                {
                    lock (_gate)
                    {
                        _pages.Add(Guid.Parse((string)json!["entry"]!["id"]!));
                    }
                }
                else
                {
                    // Under a deleted page, or after a page that isn't a sibling: a typed refusal.
                    Expect((int)status is >= 400 and < 500 && json?["code"] is not null, $"creating a draft page answered {(int)status}: {json}");
                }
                break;
            }
            case LimitedMove(var page, var parent, var inChangeset):
                await LimitedMoveAsync(Page(page), Page(parent), inChangeset);
                break;
            case PlacePage(var page, var next, var before, var inChangeset):
            {
                Guid? changeset = inChangeset ? await ChangesetAsync() : null;
                var body = new JsonObject { [before ? "before" : "after"] = Page(next).ToString() };
                if (changeset is not null)
                {
                    body["changeset"] = changeset.ToString();
                }
                if (await MoveAsync(Page(page), body) && changeset is not null)
                {
                    await AllowedAsync($"changesets/{changeset}/publish");
                }
                break;
            }
            case AddArticle(var parent, var slug):
                if (await CreateArticleAsync(RoutePrograms.Slugs[slug], Page(parent)) is { } article)
                {
                    lock (_gate)
                    {
                        _pages.Add(article);
                        _articles.Add(article);
                    }
                }
                break;
            case UnpublishLocale(var page):
                await UnpublishLocaleAsync(Page(page));
                break;
            case RevertEdit(var page, var takeDown):
            {
                var id = takeDown ? Article(page) ?? Page(page) : Page(page);
                await TakeDownAsync(id, takeDown);
                await KeepsPlaceAsync(id, async () =>
                {
                    if (await PublishedOnAsync(id) is not { } original || !await PatchAsync(id, null, "2027-04-02"))
                    {
                        return false;
                    }
                    return await PatchAsync(id, null, original);
                });
                break;
            }
            case DiscardEdit(var page, var takeDown):
            {
                var id = takeDown ? Article(page) ?? Page(page) : Page(page);
                await TakeDownAsync(id, takeDown);
                await KeepsPlaceAsync(id, async () => await PatchAsync(id, null, "2027-04-03") && await ConfirmedAsync($"entries/{id}/drafts/discard", new JsonObject()));
                break;
            }
            case ChangesetEdit(var page, var takeDown):
            {
                var id = takeDown ? Article(page) ?? Page(page) : Page(page);
                await TakeDownAsync(id, takeDown);
                await KeepsPlaceAsync(id, async () =>
                {
                    var changeset = await ChangesetAsync();
                    return await PatchAsync(id, changeset, "2027-04-04") && await AllowedAsync($"changesets/{changeset}/publish");
                });
                break;
            }
            case PublishNb(var page, var slug, var inChangeset):
                if (Article(page) is { } localized)
                {
                    await PublishNbVariantAsync(localized, slug, inChangeset);
                }
                break;
            case PublishStoryNb(var story, var slug, var inChangeset):
                if (Story(story) is { } localizedForNb)
                {
                    await PublishNbVariantAsync(localizedForNb, slug, inChangeset);
                }
                break;
            case RenameStory(var story, var slug, var inChangeset):
            {
                if (Story(story) is { } localizedStory)
                {
                    await RenameVariantAsync(localizedStory, "en", slug, inChangeset);
                }
                break;
            }
            case RenameArticle(var articleIndex, var articleSlug, var articleInChangeset):
            {
                if (Article(articleIndex) is { } localizedArticle)
                {
                    await RenameVariantAsync(localizedArticle, "en", articleSlug, articleInChangeset);
                }
                break;
            }
            case RenameShared(var kind, var canonicalSlug, var fallbackSlug, var sectionSlug, var together, var index):
            {
                Guid? canonical, fallback, section;
                Guid? category = null;
                switch (kind)
                {
                    case SharedRename.Articles:
                        (canonical, fallback, section) = (Article(1), Article(2), null);
                        break;
                    case SharedRename.Stories:
                        (canonical, fallback, section) = (Story(1), Story(3), null);
                        break;
                    case SharedRename.MountAndStory:
                        (canonical, fallback, section) = (null, Story(3), Page(1));
                        break;
                    case SharedRename.CategoryAndStory:
                        lock (_gate)
                        {
                            category = _categories.Count == 0 ? null : _categories[index % _categories.Count];
                        }
                        (canonical, fallback, section) = (null, Story(2 * index), category);
                        break;
                    default:
                        (canonical, fallback, section) = (Page(1), Article(2), Page(1));
                        break;
                }
                if (fallback is null || (kind == SharedRename.MountAndStory && section is null)
                    || (kind == SharedRename.CategoryAndStory && category is null))
                {
                    break;
                }
                Guid? anchor = kind switch
                {
                    SharedRename.MountAndStory => section,
                    SharedRename.CategoryAndStory => category,
                    SharedRename.SectionAndFallback => section,
                    _ => canonical,
                };
                string? anchorLocale = kind switch
                {
                    SharedRename.MountAndStory => null,
                    SharedRename.CategoryAndStory => "nb",
                    SharedRename.SectionAndFallback => null,
                    _ => "nb",
                };
                var anchorSlug = kind is SharedRename.MountAndStory or SharedRename.SectionAndFallback or SharedRename.CategoryAndStory ? sectionSlug : canonicalSlug;
                if (anchor is null)
                {
                    break;
                }
                if (together)
                {
                    var changeset = await ChangesetAsync();
                    var ok = await RenameVariantInChangesetAsync(anchor.Value, anchorLocale, anchorSlug, changeset)
                        && await RenameVariantInChangesetAsync(fallback.Value, "en", fallbackSlug, changeset);
                    if (!ok)
                    {
                        await AllowedAsync($"changesets/{changeset}/abandon", []);
                        break;
                    }
                    await AllowedAsync($"changesets/{changeset}/publish");
                }
                else
                {
                    await RenameVariantAsync(anchor.Value, anchorLocale, anchorSlug, inChangeset: true);
                    // Two publishes are two states: check the address after the first, as a separate step would.
                    await CheckAsync();
                    host.Clock.Advance(TimeSpan.FromSeconds(1));
                    await RenameVariantAsync(fallback.Value, "en", fallbackSlug, inChangeset: true);
                }
                break;
            }
            case SetVisibility(var page, var value, var inChangeset):
            {
                Guid? changeset = inChangeset ? await ChangesetAsync() : null;
                var body = new JsonObject { ["visibility"] = new JsonArray([.. RoutePrograms.Visibilities[value].Select(v => (JsonNode)v)]) };
                if (changeset is not null)
                {
                    body["changeset"] = changeset.ToString();
                }
                if (await ConfirmedAsync($"entries/{Page(page)}/visibility", body) && changeset is not null)
                {
                    await AllowedAsync($"changesets/{changeset}/publish");
                }
                break;
            }
            case UnpublishNb(var page):
                if (Article(page) is { } taken)
                {
                    await AllowedAsync($"entries/{taken}/unpublish", new JsonObject { ["locales"] = new JsonArray("nb") });
                }
                break;
            case UnpublishPage(var page):
                await AllowedAsync($"entries/{Page(page)}/unpublish");
                break;
            case RepublishPage(var page):
                await PublishInPlaceAsync(Page(page));
                break;
            case DeletePage(var page, var inChangeset):
                await StructuralAsync($"entries/{Page(page)}/delete", inChangeset);
                break;
            case RestorePage(var page, var inChangeset):
                // A restored page stays unpublished until it is published again, at a place its siblings leave free.
                if (await StructuralAsync($"entries/{Page(page)}/restore", inChangeset))
                {
                    await AllowedAsync($"entries/{Page(page)}/publish");
                }
                break;
            case ManualRedirect(var from, var to, var upperFrom, var upperTarget, var prefix, var toPage, var status, var belowPrefix):
            {
                static string Cased(string text, bool upper) => upper ? text.ToUpperInvariant() : text;
                var fromPath = "/r-" + Cased(RoutePrograms.Slugs[from], upperFrom) + (prefix ? "/*" : "");
                var fields = new JsonObject { ["from"] = fromPath };
                if (status == 410)
                {
                    fields["status"] = 410;
                }
                else
                {
                    string target;
                    if (prefix && belowPrefix)
                    {
                        target = "/" + Cased("r-" + RoutePrograms.Slugs[from], !upperFrom) + "/" + Cased(RoutePrograms.Slugs[to], upperTarget);
                    }
                    else if (toPage)
                    {
                        if (await CanonicalPathAsync(Page(to)) is not { } path)
                        {
                            break;
                        }
                        target = Cased(path, upperTarget);
                    }
                    else
                    {
                        target = "/r-" + Cased(RoutePrograms.Slugs[to], upperTarget);
                    }
                    fields["to"] = new JsonObject { ["kind"] = "external", ["href"] = target };
                    if (status != 301)
                    {
                        fields["status"] = status;
                    }
                }
                var (made, json) = await SendAsync(HttpMethod.Post, "entries", new JsonObject { ["type"] = "redirect", ["site"] = site, ["fields"] = fields });
                if (made != HttpStatusCode.Created)
                {
                    Expect((int)made is >= 400 and < 500 && json?["code"] is not null, $"creating the redirect '{fromPath}' answered {(int)made}: {json}");
                    break;
                }
                await AllowedAsync($"entries/{json!["entry"]!["id"]}/publish");
                break;
            }
            case Mount(var page):
                if (_settings is null)
                {
                    var (status, json) = await SendAsync(HttpMethod.Post, "entries", new JsonObject
                    {
                        ["type"] = "settings", ["site"] = site, ["fields"] = new JsonObject { ["newsPage"] = Page(page).ToString() },
                    });
                    if (status == HttpStatusCode.Conflict)
                    {
                        // A concurrent Mount created it first.
                        var (_, found) = await SendAsync(HttpMethod.Get, $"singletons/settings?site={site}", null);
                        _settings ??= Guid.Parse((string)found!["id"]!);
                        break;
                    }
                    if (status == HttpStatusCode.UnprocessableEntity && json?["code"] is not null)
                    {
                        // The page is deleted: a typed refusal.
                        break;
                    }
                    Expect(status == HttpStatusCode.Created, $"creating the settings: {json}");
                    _settings = Guid.Parse((string)json!["entry"]!["id"]!);
                }
                else
                {
                    await SendAsync(HttpMethod.Patch, $"entries/{_settings}", new JsonObject { ["set"] = new JsonObject { ["newsPage"] = Page(page).ToString() } });
                }
                await AllowedAsync($"entries/{_settings}/publish");
                break;
            case DraftMount(var page, var dropping):
                if (_settings is { } settings)
                {
                    await DraftAndDropAsync(settings, "newsPage", page is { } p ? Page(p).ToString() : null, dropping);
                }
                break;
            case DraftMountTwin(var dropping):
                if (_settings is { } mounted && await TwinOfNewsPageAsync(mounted) is { } twin)
                {
                    await DraftAndDropAsync(mounted, "newsPage", twin.ToString(), dropping);
                }
                break;
            case DraftRename(var page, var slug, var dropping):
                await DraftAndDropAsync(Page(page), "slug", RoutePrograms.Slugs[slug], dropping);
                break;
            case PendingRename(var page, var slug):
                await WriteAsync(HttpMethod.Patch, $"entries/{Page(page)}",
                    new JsonObject { ["changeset"] = (await OpenAsync()).ToString(), ["set"] = new JsonObject { ["slug"] = RoutePrograms.Slugs[slug] } });
                break;
            case DraftInLayer(var layer, var page, var slug, var rename):
                await WriteAsync(HttpMethod.Patch, $"entries/{Page(page)}", new JsonObject
                {
                    ["changeset"] = (await LayerAsync(layer)).ToString(),
                    ["set"] = rename
                        ? new JsonObject { ["slug"] = RoutePrograms.Slugs[slug] }
                        : new JsonObject { [layer == 0 ? "summary" : "heading"] = "Layer " + layer },
                });
                break;
            case PublishLayer(var layer):
                await PublishLayerAsync(layer);
                break;
            case PendingAdd(var parent, var slug, var underPending):
            {
                var pending = await CreatedInOpenAsync();
                var under = underPending && pending.Count > 0 ? pending[parent % pending.Count] : Page(parent);
                await WriteAsync(HttpMethod.Post, "entries", new JsonObject
                {
                    ["type"] = "landingPage", ["site"] = site, ["changeset"] = (await OpenAsync()).ToString(), ["parent"] = under.ToString(),
                    ["fields"] = new JsonObject { ["slug"] = RoutePrograms.Slugs[slug], ["heading"] = "Pending", ["publishedOn"] = "2027-03-01" },
                });
                break;
            }
            case PendingMove(var page, var parent):
                await PendingMoveAsync(Page(page), Page(parent), loop: false);
                break;
            case PendingReorder(var page, var next, var before):
                await PendingReorderAsync(page, next, before);
                break;
            case PendingLoop(var page, var below):
            {
                // A landing page (articles take no children) under itself or a page below it in the changeset's tree.
                var moved = Page(page);
                bool isArticle;
                lock (_gate)
                {
                    isArticle = _articles.Contains(moved);
                }
                if (isArticle)
                {
                    break;
                }
                var open = await OpenAsync();
                var outside = await LayerTreeAsync(null);
                // Below it only by the changeset's own moves first (the walk that missed those is what #211 was): when there
                // is none, the changeset first moves another page under it, if that is no loop itself.
                var layered = await LayerTreeAsync(open);
                if (!_concurrent && Page(below) is var other && other != moved && !layered.Above(moved).Contains(other)
                    && !_pages.Any(p => p != moved && layered.Above(p).Contains(moved) && !outside.Above(p).Contains(moved)))
                {
                    await PendingMoveAsync(other, moved, loop: false);
                }
                var tree = await LayerTreeAsync(open);
                var under = _pages.Where(p => p != moved && tree.Above(p).Contains(moved)).Order().ToList();
                var theirs = under.Where(p => !outside.Above(p).Contains(moved)).ToList();
                var pick = theirs.Count > 0 ? theirs : under;
                await PendingMoveAsync(moved, pick.Count == 0 ? moved : pick[below % pick.Count], loop: true);
                break;
            }
            case PendingEdit(var page):
                await WriteAsync(HttpMethod.Patch, $"entries/{Page(page)}",
                    new JsonObject { ["changeset"] = (await OpenAsync()).ToString(), ["set"] = new JsonObject { ["heading"] = "Pending edit" } });
                break;
            case PendingRemove(var page, var createdThere):
            {
                if (_open is not { } open)
                {
                    break;
                }
                var pending = await CreatedInOpenAsync();
                if (!createdThere || pending.Count == 0)
                {
                    await ConfirmedAsync($"changesets/{open}/entries/{Page(page)}/remove", []);
                    break;
                }
                // A page created there goes unless pages created there are under it (#204): then it is refused, naming them.
                // Concurrent rounds may add or remove such a page meanwhile, so only a typed answer is asked of them.
                var entry = pending[page % pending.Count];
                if (_concurrent)
                {
                    await ConfirmedAsync($"changesets/{open}/entries/{entry}/remove", []);
                    break;
                }
                var under = new List<Guid>();
                foreach (var other in pending.Where(p => p != entry))
                {
                    var (status, json) = await SendAsync(HttpMethod.Get, $"entries/{other}?changeset={open}", null);
                    Expect(status == HttpStatusCode.OK, $"reading {other} in the changeset answered {(int)status}: {json}");
                    if ((string?)json!["sys"]!["parent"] == entry.ToString())
                    {
                        under.Add(other);
                    }
                }
                under.Sort();
                foreach (var dryRun in (bool[])[true, false])
                {
                    var (status, json, _) = await SendWithTokenAsync($"changesets/{open}/entries/{entry}/remove" + (dryRun ? "?dryRun=true" : ""), [], null);
                    if (under.Count == 0)
                    {
                        Expect(status == HttpStatusCode.OK, $"removing {entry}, with nothing under it, answered {(int)status}: {json}");
                    }
                    else
                    {
                        Expect(status == HttpStatusCode.UnprocessableEntity && (string?)json?["reason"] == "draftedChildren",
                            $"removing {entry}, with {string.Join(", ", under)} under it, answered {(int)status}: {json}");
                        var named = json!["children"]!.AsArray().Select(c => Guid.Parse((string)c!)).ToList();
                        Expect(named.SequenceEqual(under), $"draftedChildren named {string.Join(", ", named)}, not {string.Join(", ", under)}");
                    }
                }
                break;
            }
            case PendingClose(var abandon):
            {
                if (_open is not { } open)
                {
                    break;
                }
                var pending = await CreatedInOpenAsync();
                if (abandon ? await ConfirmedAsync($"changesets/{open}/abandon", []) : await AllowedAsync($"changesets/{open}/publish"))
                {
                    _open = null;
                    if (!abandon)
                    {
                        lock (_gate)
                        {
                            _pages.AddRange(pending);
                        }
                    }
                }
                break;
            }
            case AddStory(var slug):
            {
                var (status, json) = await SendAsync(HttpMethod.Post, "entries", new JsonObject
                {
                    ["type"] = "story", ["site"] = site,
                    ["fields"] = new JsonObject { ["slug"] = RoutePrograms.Slugs[slug], ["heading"] = "Story", ["publishedOn"] = "2027-03-01" },
                });
                Expect(status == HttpStatusCode.Created, $"creating a story: {json}");
                var storyId = Guid.Parse((string)json!["entry"]!["id"]!);
                if (await AllowedAsync($"entries/{storyId}/publish"))
                {
                    lock (_gate)
                    {
                        _stories.Add(storyId);
                    }
                }
                break;
            }
            case AddPrefixCategory(var slug, var nbSlug):
            {
                var (status, json) = await SendAsync(HttpMethod.Post, "entries", new JsonObject
                {
                    ["type"] = "category", ["site"] = site,
                    ["fields"] = new JsonObject { ["name"] = "Category " + RoutePrograms.Slugs[slug], ["slug"] = RoutePrograms.Slugs[slug] },
                });
                if (status != HttpStatusCode.Created || !await AllowedAsync($"entries/{json!["entry"]!["id"]}/publish"))
                {
                    break;
                }
                var categoryId = Guid.Parse((string)json["entry"]!["id"]!);
                var (made, _) = await SendAsync(HttpMethod.Post, $"entries/{categoryId}/locales", new JsonObject
                {
                    ["locale"] = "nb", ["from"] = "en", ["fields"] = new JsonObject { ["slug"] = RoutePrograms.Slugs[nbSlug] },
                });
                if (made != HttpStatusCode.Created || !await AllowedAsync($"entries/{categoryId}/publish"))
                {
                    break;
                }
                lock (_gate)
                {
                    _categories.Add(categoryId);
                }
                break;
            }
            case AddPrefixedStory(var category, var slug):
            {
                Guid? parentCategory;
                lock (_gate)
                {
                    parentCategory = _categories.Count == 0 ? null : _categories[category % _categories.Count];
                }
                if (parentCategory is null)
                {
                    break;
                }
                var (status, json) = await SendAsync(HttpMethod.Post, "entries", new JsonObject
                {
                    ["type"] = "story", ["site"] = site,
                    ["fields"] = new JsonObject
                    {
                        ["slug"] = RoutePrograms.Slugs[slug], ["heading"] = "Prefixed story", ["publishedOn"] = "2027-03-01",
                        ["category"] = parentCategory.ToString(),
                    },
                });
                if (status != HttpStatusCode.Created || !await AllowedAsync($"entries/{json!["entry"]!["id"]}/publish"))
                {
                    break;
                }
                var storyId = Guid.Parse((string)json["entry"]!["id"]!);
                lock (_gate)
                {
                    _stories.Add(storyId);
                }
                break;
            }
        }
    }

    /// <summary>Renames one locale's slug (the invariant slug for null) now, or in a changeset and publishes it.</summary>
    private async Task RenameVariantAsync(Guid entry, string? locale, int slug, bool inChangeset)
    {
        if (inChangeset)
        {
            var changeset = await ChangesetAsync();
            if (!await RenameVariantInChangesetAsync(entry, locale, slug, changeset))
            {
                await AllowedAsync($"changesets/{changeset}/abandon", []);
                return;
            }
            await AllowedAsync($"changesets/{changeset}/publish");
            return;
        }
        var body = new JsonObject { ["set"] = new JsonObject { ["slug"] = RoutePrograms.Slugs[slug] } };
        if (locale is not null)
        {
            body["locale"] = locale;
        }
        body["target"] = "shared";
        var (status, json) = await SendAsync(HttpMethod.Patch, $"entries/{entry}", body);
        if (status != HttpStatusCode.OK)
        {
            Expect((int)status is >= 400 and < 500 && json?["code"] is not null, $"renaming {entry}'s {locale ?? "invariant"} variant answered {(int)status}: {json}");
            return;
        }
        await AllowedAsync($"entries/{entry}/publish");
    }

    /// <summary>Renames one locale's slug (the invariant slug for null) in an existing changeset; false on a typed refusal.</summary>
    private async Task<bool> RenameVariantInChangesetAsync(Guid entry, string? locale, int slug, Guid changeset)
    {
        var body = new JsonObject
        {
            ["changeset"] = changeset.ToString(),
            ["set"] = new JsonObject { ["slug"] = RoutePrograms.Slugs[slug] },
        };
        if (locale is not null)
        {
            body["locale"] = locale;
        }
        var (status, json) = await SendAsync(HttpMethod.Patch, $"entries/{entry}", body);
        if (status == HttpStatusCode.OK)
        {
            return true;
        }
        Expect((int)status is >= 400 and < 500 && json?["code"] is not null, $"renaming {entry}'s {locale ?? "invariant"} variant in a changeset answered {(int)status}: {json}");
        return false;
    }

    /// <summary>
    /// Gives an article or story an nb variant with a slug of its own (or renames the one it has), published now or in
    /// a changeset.
    /// </summary>
    private async Task PublishNbVariantAsync(Guid localized, int slug, bool inChangeset)
    {
        var nb = new JsonObject { ["slug"] = RoutePrograms.Slugs[slug], ["heading"] = "Artikkel " + RoutePrograms.Slugs[slug] };
        // A first nb variant is added in the shared draft; one it has is renamed now or in a changeset.
        var (added, _) = await SendAsync(HttpMethod.Post, $"entries/{localized}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = nb.DeepClone() });
        Guid? changeset = added != HttpStatusCode.Created && inChangeset ? await ChangesetAsync() : null;
        if (added != HttpStatusCode.Created)
        {
            var body = new JsonObject { ["locale"] = "nb", ["set"] = nb };
            body[changeset is null ? "target" : "changeset"] = changeset?.ToString() ?? "shared";
            var (status, json) = await SendAsync(HttpMethod.Patch, $"entries/{localized}", body);
            if (status != HttpStatusCode.OK)
            {
                Expect((int)status is >= 400 and < 500 && json?["code"] is not null, $"renaming {localized}'s nb variant answered {(int)status}: {json}");
                return;
            }
        }
        await AllowedAsync(changeset is null ? $"entries/{localized}/publish" : $"changesets/{changeset}/publish");
    }

    /// <summary>The changeset the pending commands write into: opened by the first of them after the last one was closed.</summary>
    private Guid? _open;

    private async Task<Guid> OpenAsync() => _open ??= await ChangesetAsync();

    /// <summary>The pages created in the open changeset that are still there.</summary>
    private async Task<List<Guid>> CreatedInOpenAsync()
    {
        var created = new List<Guid>();
        if (_open is not { } open)
        {
            return created;
        }
        await using var connection = await TestDb.OpenAsync(host.ConnectionString);
        await using var command = connection.Command("SELECT id FROM aronia.entries e WHERE created_in = $1 AND lifecycle = 'active' AND type = 'landingPage' ORDER BY id");
        command.Bind(open);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            created.Add(reader.GetGuid(0));
        }
        return created;
    }

    /// <summary>A write that answers what it made or changed, or a typed refusal; true when it took effect.</summary>
    private async Task<bool> WriteAsync(HttpMethod method, string path, JsonObject body)
    {
        var (status, json) = await SendAsync(method, path, body);
        Expect(status is HttpStatusCode.OK or HttpStatusCode.Created || ((int)status is >= 400 and < 500 && json?["code"] is not null),
            $"{method} {path} answered {(int)status}: {json}");
        return status is HttpStatusCode.OK or HttpStatusCode.Created;
    }

    /// <summary>Sets a field in a draft, drafts a story in the same layer, and drops the first draft.</summary>
    private async Task DraftAndDropAsync(Guid entry, string field, string? value, Dropping dropping)
    {
        var (read, before) = await SendAsync(HttpMethod.Get, $"entries/{entry}", null);
        if (read != HttpStatusCode.OK)
        {
            return;
        }
        var was = before!["fields"]![field] is JsonObject reference ? reference["id"]!.DeepClone() : before["fields"]![field]?.DeepClone();
        var changeset = dropping == Dropping.InChangeset ? (await ChangesetAsync()).ToString() : null;
        JsonObject In(JsonObject body)
        {
            body[changeset is null ? "target" : "changeset"] = changeset ?? "shared";
            return body;
        }
        async Task<bool> SetAsync(JsonNode? to)
        {
            var (status, json) = await SendAsync(HttpMethod.Patch, $"entries/{entry}", In(new JsonObject { ["set"] = new JsonObject { [field] = to } }));
            Expect(status == HttpStatusCode.OK || ((int)status is >= 400 and < 500 && json?["code"] is not null), $"drafting {field} of {entry} answered {(int)status}: {json}");
            return status == HttpStatusCode.OK;
        }
        if (!await SetAsync(value))
        {
            return;
        }
        await SendAsync(HttpMethod.Post, "entries", In(new JsonObject
        {
            ["type"] = "story", ["site"] = site,
            ["fields"] = new JsonObject { ["slug"] = "drafted", ["heading"] = "Story", ["publishedOn"] = "2027-03-01" },
        }));
        if (field == "slug")
        {
            // A page drafted below the renamed one, which goes back below its published path when the rename goes.
            await SendAsync(HttpMethod.Post, "entries", In(new JsonObject
            {
                ["type"] = "landingPage", ["site"] = site, ["parent"] = entry.ToString(),
                ["fields"] = new JsonObject { ["slug"] = "below", ["heading"] = "Below", ["publishedOn"] = "2027-03-01" },
            }));
        }
        switch (dropping)
        {
            case Dropping.Discard:
                await ConfirmedAsync($"entries/{entry}/drafts/discard", new JsonObject { ["target"] = "shared" });
                break;
            case Dropping.Undo:
                await SetAsync(was);
                break;
            case Dropping.InChangeset:
                await ConfirmedAsync($"changesets/{changeset}/entries/{entry}/remove", []);
                break;
        }
    }

    /// <summary>A new unpublished page with the parent and slug of the news page the settings point to in the shared draft; null when there is none, or it is deleted.</summary>
    private async Task<Guid?> TwinOfNewsPageAsync(Guid settings)
    {
        var (_, drafted) = await SendAsync(HttpMethod.Get, $"entries/{settings}", null);
        if (drafted?["fields"]?["newsPage"] is not JsonObject news)
        {
            return null;
        }
        var (read, page) = await SendAsync(HttpMethod.Get, $"entries/{news["id"]}", null);
        if (read != HttpStatusCode.OK)
        {
            return null;
        }
        var body = new JsonObject
        {
            ["type"] = "landingPage", ["site"] = site, ["target"] = "shared",
            ["fields"] = new JsonObject { ["slug"] = page!["fields"]!["slug"]?.DeepClone(), ["heading"] = "Twin", ["publishedOn"] = "2027-03-01" },
        };
        if ((string?)page["sys"]?["parent"] is { } parent)
        {
            body["parent"] = parent;
        }
        var (status, json) = await SendAsync(HttpMethod.Post, "entries", body);
        Expect(status == HttpStatusCode.Created || ((int)status is >= 400 and < 500 && json?["code"] is not null), $"creating a page beside the news page answered {(int)status}: {json}");
        if (status != HttpStatusCode.Created)
        {
            return null;
        }
        var created = Guid.Parse((string)json!["entry"]!["id"]!);
        lock (_gate)
        {
            _pages.Add(created);
        }
        return created;
    }

    private async Task<string?> CanonicalPathAsync(Guid entry)
    {
        await using var connection = await TestDb.OpenAsync(host.ConnectionString);
        await using var command = connection.Command(
            "SELECT path FROM aronia.routes WHERE entry_id = $1 AND kind = 'canonical' ORDER BY CASE WHEN locale = $2 THEN 0 ELSE 1 END LIMIT 1");
        command.Bind(entry);
        command.Bind(_locales[0]);
        return await command.ExecuteScalarAsync() as string;
    }

    private async Task<Guid?> CreatePageAsync(string slug, Guid? parent)
    {
        var body = new JsonObject
        {
            ["type"] = "landingPage", ["site"] = site, ["target"] = "shared",
            ["fields"] = new JsonObject { ["slug"] = slug, ["heading"] = "Page " + slug, ["publishedOn"] = "2027-03-01" },
        };
        if (parent is not null)
        {
            body["parent"] = parent.ToString();
        }
        var (status, json) = await SendAsync(HttpMethod.Post, "entries", body);
        if (parent is not null && (int)status is >= 400 and < 500 && json?["code"] is not null)
        {
            // Under a deleted page: a typed refusal.
            return null;
        }
        Expect(status == HttpStatusCode.Created, $"creating a page: {json}");
        var id = Guid.Parse((string)json!["entry"]!["id"]!);
        return await AllowedAsync($"entries/{id}/publish") ? id : null;
    }

    private Guid? _author;

    /// <summary>A read token in every visibility group: it reads every live page, members-only ones included.</summary>
    private string? _reader;

    private async Task CreateReaderAsync()
    {
        var (status, json) = await SendAsync(HttpMethod.Post, "tokens", new JsonObject
        {
            ["kind"] = "read", ["site"] = site, ["name"] = "Every group", ["groups"] = new JsonArray("members", "staff"),
        });
        Expect(status is HttpStatusCode.OK or HttpStatusCode.Created, $"creating a read token: {json}");
        _reader = (string)json!["secret"]!;
    }

    /// <summary>
    /// The articles' author, made once before the program (a concurrent round's articles would each make one, and the
    /// second "Kari" would be refused as not unique).
    /// </summary>
    private async Task CreateAuthorAsync()
    {
        var (made, author) = await SendAsync(HttpMethod.Post, "entries", new JsonObject { ["type"] = "author", ["fields"] = new JsonObject { ["name"] = "Kari" } });
        Expect(made == HttpStatusCode.Created, $"creating an author: {author}");
        var id = Guid.Parse((string)author!["entry"]!["id"]!);
        Expect(await AllowedAsync($"entries/{id}/publish"), "publishing the author");
        _author = id;
    }

    /// <summary>An article in en under a page, published; null where the parent refuses it (deleted, or not live).</summary>
    private async Task<Guid?> CreateArticleAsync(string slug, Guid parent)
    {
        var (status, json) = await SendAsync(HttpMethod.Post, "entries", new JsonObject
        {
            ["type"] = "article", ["site"] = site, ["target"] = "shared", ["locale"] = "en", ["parent"] = parent.ToString(),
            ["fields"] = new JsonObject { ["slug"] = slug, ["heading"] = "Article " + slug, ["publishedOn"] = "2027-03-01", ["author"] = _author.ToString() },
        });
        if ((int)status is >= 400 and < 500 && json?["code"] is not null)
        {
            return null;
        }
        Expect(status == HttpStatusCode.Created, $"creating an article: {json}");
        var created = Guid.Parse((string)json!["entry"]!["id"]!);
        return await AllowedAsync($"entries/{created}/publish") ? created : null;
    }

    /// <summary>
    /// Unpublishes a page's en variant: a localized page leaves the live tree and stays where the shared draft's tree
    /// showed it, under its parent (M14-A2: its invariant draft carries the place although its invariant part stays published).
    /// </summary>
    private async Task UnpublishLocaleAsync(Guid page)
    {
        Guid? parent;
        await using (var connection = await TestDb.OpenAsync(host.ConnectionString))
        {
            await using var command = connection.Command("SELECT parent_id FROM aronia.placements WHERE entry_id = $1");
            command.Bind(page);
            parent = await command.ExecuteScalarAsync() switch { Guid p => p, string p => Guid.Parse(p), _ => null };
        }
        var shown = await TreeChildrenAsync(parent);
        if (!await AllowedAsync($"entries/{page}/unpublish", new JsonObject { ["locales"] = new JsonArray("en") }) || _concurrent || !shown.Contains(page))
        {
            return;
        }
        var after = await TreeChildrenAsync(parent);
        Expect(after.SequenceEqual(shown),
            $"Unpublishing {page}'s last locale showed its siblings as [{string.Join(", ", after)}], before [{string.Join(", ", shown)}].");
    }

    /// <summary>
    /// A move, confirmed with its dry run's token when it moves a published page now (M14-A2); true when it took effect.
    /// </summary>
    /// <summary>
    /// A move into the open changeset, checked against the tree as the changeset has it: under the page itself or a page
    /// below it there, the dry run and the call are refused with <c>treeCycle</c> (when the parent could hold it otherwise:
    /// an active landing page not created in a changeset), or with <c>entry</c> when the page itself is deleted; elsewhere, never with <c>treeCycle</c> (#211).
    /// </summary>
    private async Task PendingMoveAsync(Guid page, Guid parent, bool loop)
    {
        var open = await OpenAsync();
        var body = new JsonObject { ["parent"] = parent.ToString(), ["changeset"] = open.ToString() };
        if (_concurrent)
        {
            await MoveAsync(page, body);
            return;
        }
        var tree = await LayerTreeAsync(open);
        var cycle = parent == page || tree.Above(parent).Contains(page);
        Expect(!loop || cycle, $"{parent} was picked below {page} in {open}, but the changeset's tree doesn't have it there.");
        var holds = tree.Holds(parent);
        foreach (var dryRun in (bool[])[true, false])
        {
            var (status, json, _) = await SendWithTokenAsync($"entries/{page}/move" + (dryRun ? "?dryRun=true" : ""), (JsonObject)body.DeepClone(), null);
            var reason = (string?)json?["reason"];
            if (!tree.Active(page))
            {
                Expect(status == HttpStatusCode.NotFound && reason == "entry",
                    $"moving {page}, which is deleted, answered {(int)status} {reason}{(dryRun ? " (dry run)" : "")}: {json}");
            }
            else if (cycle && holds)
            {
                Expect(status == HttpStatusCode.UnprocessableEntity && reason == "treeCycle",
                    $"moving {page} under {parent}, which the changeset has below it, answered {(int)status} {reason}{(dryRun ? " (dry run)" : "")}: {json}");
            }
            else
            {
                Expect(status == HttpStatusCode.OK || ((int)status is >= 400 and < 500 && json?["code"] is not null && (!cycle ? reason != "treeCycle" : true)),
                    $"moving {page} under {parent} answered {(int)status} {reason}{(dryRun ? " (dry run)" : "")}: {json}");
            }
            if (status != HttpStatusCode.OK)
            {
                return;
            }
        }
    }

    /// <summary>A move that only changes a page's place among the pages under a parent created in the open changeset (#755).</summary>
    private async Task PendingReorderAsync(int page, int next, bool before)
    {
        var open = await OpenAsync();
        var group = await ReorderableAsync(open);
        if (group.Count < 2)
        {
            if (await AddPendingAsync(open, Page(page), "a") is not { } parent)
            {
                return;
            }
            await AddPendingAsync(open, parent, "b");
            await AddPendingAsync(open, parent, "c");
            group = await ReorderableAsync(open);
            if (group.Count < 2)
            {
                return;
            }
        }
        var moving = group[page % group.Count];
        var target = group.Where(p => p != moving).ElementAt(next % (group.Count - 1));
        var above = (await LayerTreeAsync(open)).Above(moving)[0];
        var body = new JsonObject { [before ? "before" : "after"] = target.ToString(), ["changeset"] = open.ToString() };
        foreach (var path in (string[])[$"entries/{moving}/move?dryRun=true", $"entries/{moving}/move"])
        {
            var (status, json, _) = await SendWithTokenAsync(path, (JsonObject)body.DeepClone(), null);
            Expect(status == HttpStatusCode.OK, $"putting {moving} {(before ? "before" : "after")} {target} under {above} in {open} answered {(int)status}: {json}");
        }
        var (read, tree) = await SendAsync(HttpMethod.Get, $"sites/{site}/tree?root={above}&depth=1&limit=200&count=true&changeset={open}", null);
        Expect(read == HttpStatusCode.OK, $"sites.tree answered {(int)read}: {tree}");
        var shown = tree!["items"]!.AsArray().Where(i => (int)i!["depth"]! == 1).Select(i => Guid.Parse((string)i!["id"]!)).ToList();
        CheckChildCount(tree, shown.Count, above);
        Expect(shown.IndexOf(moving) == shown.IndexOf(target) + (before ? -1 : 1),
            $"{moving} was put {(before ? "before" : "after")} {target}, but {open}'s tree shows [{string.Join(", ", shown)}].");
    }

    /// <summary>The pages under one parent the open changeset created, where it has two or more; else none.</summary>
    private async Task<List<Guid>> ReorderableAsync(Guid open)
    {
        var created = await CreatedInOpenAsync();
        var tree = await LayerTreeAsync(open);
        return created.Where(p => tree.Above(p) is [var parent, ..] && created.Contains(parent))
            .GroupBy(p => tree.Above(p)[0]).Where(g => g.Count() > 1).OrderBy(g => g.Key).FirstOrDefault()?.ToList() ?? [];
    }

    /// <summary>A page created in the open changeset; null where its parent refuses it (deleted, or a leaf).</summary>
    private async Task<Guid?> AddPendingAsync(Guid open, Guid parent, string slug)
    {
        var (status, json) = await SendAsync(HttpMethod.Post, "entries", new JsonObject
        {
            ["type"] = "landingPage", ["site"] = site, ["changeset"] = open.ToString(), ["parent"] = parent.ToString(),
            ["fields"] = new JsonObject { ["slug"] = slug, ["heading"] = "Pending", ["publishedOn"] = "2027-03-01" },
        });
        if ((int)status is >= 400 and < 500 && json?["code"] is not null)
        {
            return null;
        }
        Expect(status == HttpStatusCode.Created, $"creating a page in {open}: {json}");
        return Guid.Parse((string)json!["entry"]!["id"]!);
    }

    /// <summary>The tree as a changeset has it: each page's parent (its move or create there, else its placement, else its drafted place).</summary>
    private sealed class LayerTree(Dictionary<Guid, Guid?> parents, Dictionary<Guid, (string Type, bool Active, bool Created)> entries)
    {
        /// <summary>The pages above a page, nearest first, up to the top or the first page met twice.</summary>
        public List<Guid> Above(Guid page)
        {
            var above = new List<Guid>();
            for (var current = parents.GetValueOrDefault(page); current is { } id && !above.Contains(id); current = parents.GetValueOrDefault(id))
            {
                above.Add(id);
            }
            return above;
        }

        /// <summary>Whether a page isn't deleted: pages that weren't live can still be below one that is.</summary>
        public bool Active(Guid page) => entries.TryGetValue(page, out var e) && e.Active;

        /// <summary>Whether a page could take a landing page or article as a child, apart from where it is.</summary>
        public bool Holds(Guid parent) => entries.TryGetValue(parent, out var e) && e.Type == "landingPage" && e.Active && !e.Created;
    }

    /// <summary>The tree as a changeset has it, or (null) as the shared draft and the published tree have it.</summary>
    private async Task<LayerTree> LayerTreeAsync(Guid? layer)
    {
        var parents = new Dictionary<Guid, Guid?>();
        var entries = new Dictionary<Guid, (string, bool, bool)>();
        await using var connection = await TestDb.OpenAsync(host.ConnectionString);
        await using (var command = connection.Command("SELECT id, type, lifecycle, CASE WHEN created_in IS NULL THEN 0 ELSE 1 END FROM aronia.entries"))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                entries[reader.GetGuid(0)] = (reader.GetString(1), reader.GetString(2) == "active", Convert.ToInt64(reader.GetValue(3)) == 1);
            }
        }
        await using (var command = connection.Command("SELECT entry_id, parent_id FROM aronia.draft_places"))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                parents[reader.GetGuid(0)] = reader.IsDBNull(1) ? null : reader.GetGuid(1);
            }
        }
        await using (var command = connection.Command("SELECT entry_id, parent_id FROM aronia.placements"))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                parents[reader.GetGuid(0)] = reader.IsDBNull(1) ? null : reader.GetGuid(1);
            }
        }
        var changes = new List<(Guid Entry, string Kind, string Payload)>();
        await using (var command = connection.Command("SELECT entry_id, kind, payload::text FROM aronia.changes WHERE changeset_id = $1 AND kind IN ('create', 'move')"))
        {
            command.Bind(layer ?? Guid.Empty);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                changes.Add((reader.GetGuid(0), reader.GetString(1), reader.GetString(2)));
            }
        }
        foreach (var (entry, _, payload) in changes.OrderBy(c => c.Kind == "move"))
        {
            if (JsonNode.Parse(payload) is JsonObject json && json.ContainsKey("parent"))
            {
                parents[entry] = Guid.TryParse((string?)json["parent"], out var parent) ? parent : null;
            }
        }
        return new LayerTree(parents, entries);
    }

    private async Task<bool> MoveAsync(Guid page, JsonObject body)
    {
        var (dryStatus, dry, token) = await SendWithTokenAsync($"entries/{page}/move?dryRun=true", (JsonObject)body.DeepClone(), null);
        if (dryStatus != HttpStatusCode.OK)
        {
            Expect((int)dryStatus is >= 400 and < 500 && dry?["code"] is not null, $"moving {page} (dry run) answered {(int)dryStatus}: {dry}");
            return false;
        }
        var (status, json, _) = await SendWithTokenAsync($"entries/{page}/move", body, token);
        if (status == HttpStatusCode.OK)
        {
            return true;
        }
        // A concurrent round can change what the dry run saw.
        Expect((int)status is >= 400 and < 500 && json?["code"] is not null, $"moving {page} answered {(int)status}: {json}");
        return false;
    }

    /// <summary>
    /// Publishes a page; one that wasn't placed takes the place the shared draft's tree showed it in among the pages
    /// that are placed (its draft key, moved on past a placed sibling holding it, which the tree orders it after).
    /// </summary>
    private Task PublishInPlaceAsync(Guid page) => KeepsPlaceAsync(page, () => AllowedAsync($"entries/{page}/publish"));

    /// <summary>
    /// Runs a write on a page that isn't placed and checks that it kept its place (M14-A4): when the write left it
    /// unplaced, the shared draft's tree shows the same children under its drafted parent; when it placed the page, the
    /// placed children are in the order that tree showed (its draft key, moved on past a placed sibling holding it).
    /// A page under a deleted parent, which the tree hides (and <c>sites.tree</c> has no such root), keeps its drafted
    /// place row as it was while the write leaves it unplaced. Placed pages, deleted pages under a live parent and
    /// concurrent rounds only run the write.
    /// </summary>
    private async Task KeepsPlaceAsync(Guid page, Func<Task<bool>> write)
    {
        DraftPlace? place;
        await using (var connection = await TestDb.OpenAsync(host.ConnectionString))
        {
            place = await DraftPlaceAsync(connection, page);
        }
        if (place is { ParentLive: false })
        {
            if (!await write() || _concurrent)
            {
                return;
            }
            await using var connection = await TestDb.OpenAsync(host.ConnectionString);
            if (!await PlacedAsync(connection, page))
            {
                var now = await DraftPlaceAsync(connection, page);
                Expect(now == place,
                    $"A write on {page}, unplaced under the deleted page {place.Parent}, changed its drafted place from ({place.Parent}, {place.Key}) to {(now is null ? "none" : $"({now.Parent}, {now.Key})")}.");
            }
            return;
        }
        var shown = place is null || _concurrent ? [] : await TreeChildrenAsync(place.Parent);
        if (!await write() || place is null || _concurrent || !shown.Contains(page))
        {
            return;
        }
        await using (var connection = await TestDb.OpenAsync(host.ConnectionString))
        {
            if (!await PlacedAsync(connection, page))
            {
                var after = await TreeChildrenAsync(place.Parent);
                Expect(after.SequenceEqual(shown),
                    $"A write on {page}, which isn't placed, showed its siblings as [{string.Join(", ", after)}], before [{string.Join(", ", shown)}].");
                return;
            }
            var children = await PlacementChildrenAsync(connection, place.Parent);
            var expected = shown.Where(children.Contains).ToList();
            Expect(expected.SequenceEqual(children),
                $"Publishing {page} placed its siblings as [{string.Join(", ", children)}], but the shared draft's tree showed [{string.Join(", ", expected)}].");
        }
    }

    private sealed record DraftPlace(Guid? Parent, string? Key, bool ParentLive);

    /// <summary>
    /// A page's drafted place (null when it is placed or has none): its parent, its sort key, and whether the parent is
    /// live (a deleted parent hides the page from the tree, and <c>sites.tree</c> has no such root).
    /// </summary>
    private static async Task<DraftPlace?> DraftPlaceAsync(TestDb connection, Guid page)
    {
        await using var command = connection.Command("""
            SELECT dp.parent_id, dp.sort_key,
                   dp.parent_id IS NULL OR EXISTS (SELECT 1 FROM aronia.entries pe WHERE pe.id = dp.parent_id AND pe.lifecycle = 'active')
            FROM aronia.draft_places dp
            WHERE dp.entry_id = $1 AND NOT EXISTS (SELECT 1 FROM aronia.placements p WHERE p.entry_id = dp.entry_id)
            """);
        command.Bind(page);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new DraftPlace(reader.IsDBNull(0) ? null : reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetBoolean(2))
            : null;
    }

    /// <summary>
    /// With <paramref name="takeDown"/>, unpublishes the page's last locale first (an article leaves its placement while its
    /// invariant part stays published, the case whose empty shared draft every drop path deleted with the place).
    /// </summary>
    private async Task TakeDownAsync(Guid page, bool takeDown)
    {
        if (takeDown)
        {
            await UnpublishLocaleAsync(page);
        }
    }

    /// <summary>A page's publishedOn in the shared draft (null when it can't be read: deleted, say).</summary>
    private async Task<string?> PublishedOnAsync(Guid page)
    {
        var (status, json) = await SendAsync(HttpMethod.Get, $"entries/{page}", null);
        return status == HttpStatusCode.OK ? (string?)json?["fields"]?["publishedOn"] : null;
    }

    /// <summary>Sets a page's publishedOn (an invariant field) in the shared draft or a changeset; true when it took effect.</summary>
    private async Task<bool> PatchAsync(Guid page, Guid? changeset, string? publishedOn)
    {
        var body = new JsonObject { ["set"] = new JsonObject { ["publishedOn"] = publishedOn } };
        body[changeset is null ? "target" : "changeset"] = changeset?.ToString() ?? "shared";
        var (status, json) = await SendAsync(HttpMethod.Patch, $"entries/{page}", body);
        if (status == HttpStatusCode.OK)
        {
            return true;
        }
        Expect((int)status is >= 400 and < 500 && json?["code"] is not null, $"changing {page}'s publishedOn answered {(int)status}: {json}");
        return false;
    }

    /// <summary>A write confirmed with its dry run's token; true when it took effect (a typed refusal is allowed).</summary>
    private async Task<bool> ConfirmedAsync(string path, JsonObject body)
    {
        var (dryStatus, dry, token) = await SendWithTokenAsync(path + "?dryRun=true", (JsonObject)body.DeepClone(), null);
        if (dryStatus != HttpStatusCode.OK)
        {
            Expect((int)dryStatus is >= 400 and < 500 && dry?["code"] is not null, $"{path} (dry run) answered {(int)dryStatus}: {dry}");
            return false;
        }
        var (status, json, _) = await SendWithTokenAsync(path, body, token);
        Expect(status == HttpStatusCode.OK || ((int)status is >= 400 and < 500 && json?["code"] is not null), $"{path} answered {(int)status}: {json}");
        return status == HttpStatusCode.OK;
    }

    /// <summary>The children of a page (null: the top level) in the shared draft's tree, published or not.</summary>
    private async Task<List<Guid>> TreeChildrenAsync(Guid? parent)
    {
        var (status, json) = await SendAsync(HttpMethod.Get, parent is null ? $"sites/{site}/tree?depth=0&limit=200&count=true" : $"sites/{site}/tree?root={parent}&depth=1&limit=200&count=true", null);
        Expect(status == HttpStatusCode.OK, $"sites.tree answered {(int)status}: {json}");
        List<Guid> children = [.. json!["items"]!.AsArray().Where(i => (int)i!["depth"]! == (parent is null ? 0 : 1)).Select(i => Guid.Parse((string)i!["id"]!))];
        CheckChildCount(json, children.Count, parent);
        return children;
    }

    /// <summary>The count of a page's children is as many as the walk lists, where one answer holds them all.</summary>
    private static void CheckChildCount(JsonNode tree, int listed, Guid? parent) =>
        Expect(tree["next"] is not null || (int)tree["childCount"]!["count"]! == listed, $"sites.tree lists {listed} pages under {parent}, and counts {tree["childCount"]}.");

    private static async Task<bool> PlacedAsync(TestDb connection, Guid page)
    {
        await using var command = connection.Command("SELECT count(*) FROM aronia.placements WHERE entry_id = $1");
        command.Bind(page);
        return (long)(await command.ExecuteScalarAsync())! > 0;
    }

    private async Task<List<Guid>> PlacementChildrenAsync(TestDb connection, Guid? parent)
    {
        await using var command = connection.Command(
            $"SELECT entry_id FROM aronia.placements WHERE site_id = '{site}' AND parent_id IS NOT DISTINCT FROM $1 ORDER BY sort_key");
        command.Bind(parent);
        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetGuid(0));
        }
        return ids;
    }

    /// <summary>
    /// A move by the person limited to the section's subtree: refused unless both the page and its new parent are in the
    /// subtree as the shared draft has them (a fresh changeset has its pages where the shared draft does), and the
    /// subtree's root page itself never moves (its new place would be under a parent outside it).
    /// </summary>
    private async Task LimitedMoveAsync(Guid page, Guid parent, bool inChangeset)
    {
        var inside = await UnderSectionAsync(parent) && await UnderSectionAsync(page) && page != _section;
        Guid? changeset = inChangeset ? await ChangesetAsync() : null;
        var body = new JsonObject { ["parent"] = parent.ToString() };
        if (changeset is not null)
        {
            body["changeset"] = changeset.ToString();
        }
        var (dryStatus, dry, token) = await SendWithTokenAsync($"entries/{page}/move?dryRun=true", (JsonObject)body.DeepClone(), null, _mover);
        var (status, json) = (dryStatus, dry);
        if (dryStatus == HttpStatusCode.OK)
        {
            (status, json, _) = await SendWithTokenAsync($"entries/{page}/move", body, token, _mover);
        }
        var limited = status == HttpStatusCode.Forbidden && (string?)json?["reason"] == "missingPermission";
        Expect(status == HttpStatusCode.OK || ((int)status is >= 400 and < 500 && json?["code"] is not null), $"the limited move of {page} answered {(int)status}: {json}");
        if (!inside)
        {
            // A move to where the page already is changes nothing and answers so before anything is checked.
            Expect(status != HttpStatusCode.OK || (bool?)json?["unchanged"] == true, $"The limited move of {page} under {parent}, outside the section {_section}, took effect: {json}");
            Expect(status != HttpStatusCode.Forbidden || limited, $"The limited move of {page} under {parent} was refused as {json?["reason"]}: {json}");
            return;
        }
        Expect(!limited, $"The limited move of {page} under {parent}, both inside the section {_section}, was refused for the grant's limits: {json}");
        if (status == HttpStatusCode.OK && changeset is not null)
        {
            var (published, answer, _) = await SendWithTokenAsync($"changesets/{changeset}/publish", [], null, _mover);
            Expect(published == HttpStatusCode.OK || ((int)published is >= 400 and < 500 && (string?)answer?["reason"] != "missingPermission" && answer?["code"] is not null),
                $"Publishing the limited move of {page} inside the section answered {(int)published}: {answer}");
        }
    }

    /// <summary>Whether a page is the section or under it in the shared draft (its drafted place, else its placement), deleted pages included.</summary>
    private async Task<bool> UnderSectionAsync(Guid page)
    {
        await using var connection = await TestDb.OpenAsync(host.ConnectionString);
        await using var command = connection.Command("""
            WITH RECURSIVE up(id, depth) AS (
                SELECT $1::uuid, 0
                UNION ALL
                SELECT COALESCE(dp.parent_id, p.parent_id), up.depth + 1
                FROM up
                LEFT JOIN aronia.draft_places dp ON dp.entry_id = up.id
                LEFT JOIN aronia.placements p ON p.entry_id = up.id
                WHERE up.id IS NOT NULL AND up.depth < 64)
            SELECT count(*) FROM up WHERE id = $2::uuid
            """);
        command.Bind(page);
        command.Bind(_section);
        return (long)(await command.ExecuteScalarAsync())! > 0;
    }

    private async Task<(HttpStatusCode Status, JsonNode? Json, string? Token)> SendWithTokenAsync(string path, JsonObject body, string? token, HttpClient? client = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, new MediaTypeHeaderValue("application/json")),
        };
        if (token is not null)
        {
            request.Headers.Add("Aronia-Confirm-Token", token);
        }
        using var response = await (client ?? host.Authoring).SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text),
            response.Headers.TryGetValues("Aronia-Confirm-Token", out var values) ? values.Single() : null);
    }

    /// <summary>A delete or restore, now or recorded in a changeset published right after; true when it took effect.</summary>
    private async Task<bool> StructuralAsync(string path, bool inChangeset)
    {
        if (!inChangeset)
        {
            return await AllowedAsync(path);
        }
        var changeset = await ChangesetAsync();
        return await AllowedAsync(path, new JsonObject { ["changeset"] = changeset.ToString() }) && await AllowedAsync($"changesets/{changeset}/publish");
    }

    private async Task<Guid> ChangesetAsync()
    {
        var (status, json) = await SendAsync(HttpMethod.Post, "changesets", new JsonObject { ["title"] = "Routes" });
        Expect(status == HttpStatusCode.Created, $"creating a changeset: {json}");
        return Guid.Parse((string)json!["id"]!);
    }

    private readonly Task<Guid>?[] _layers = new Task<Guid>?[4];

    private async Task<Guid> LayerAsync(int slot)
    {
        Task<Guid> task;
        lock (_gate)
        {
            task = _layers[slot] ??= ChangesetAsync();
        }
        return await task;
    }

    private async Task PublishLayerAsync(int slot)
    {
        Task<Guid>? task;
        lock (_gate)
        {
            task = _layers[slot];
            _layers[slot] = null;
        }
        if (task is null)
        {
            return;
        }
        await AllowedAsync($"changesets/{await task}/publish");
    }

    /// <summary>Runs a write; a typed refusal (4xx with a problem) is an allowed outcome, anything else fails.</summary>
    private async Task<bool> AllowedAsync(string path, JsonObject? body = null)
    {
        var (status, json) = await SendAsync(HttpMethod.Post, path, body);
        if (status == HttpStatusCode.OK)
        {
            return true;
        }
        Expect((int)status is >= 400 and < 500 && json?["code"] is not null, $"{path} answered {(int)status}: {json}");
        return false;
    }

    private async Task<(HttpStatusCode Status, JsonNode? Json)> SendAsync(HttpMethod method, string path, JsonObject? body)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
        }
        using var response = await host.Authoring.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text));
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition)
        {
            throw new PropertyFailure(message);
        }
    }

    private static async Task<Guid[]> AllEntriesAsync(TestDb connection)
    {
        var ids = new List<Guid>();
        await using var command = connection.Command("SELECT id FROM aronia.entries");
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetGuid(0));
        }
        return [.. ids];
    }

    /// <summary>The route invariants, from storage and through resolve.</summary>
    private async Task CheckAsync()
    {
        await using var connection = await TestDb.OpenAsync(host.ConnectionString);

        // Many addresses looked up together lead where each does alone (what the statistics leave missing addresses out by).
        var (_, _, differences) = await LeadsSomewhere.CompareAsync(host, site, "/", "/nothing", "/nb");
        Expect(differences.Count == 0, "Addresses looked up together: " + string.Join("; ", differences));

        // The tree index follows the placements: every published document's parent and sort key are its placement's.
        await using (var command = connection.Command(Invariants.TreeColumnsSql))
        {
            var stale = (long)(await command.ExecuteScalarAsync())!;
            Expect(stale == 0, $"{stale} published documents have a parent or sort key that isn't their placement's.");
        }
        await using (var command = connection.Command(Invariants.SharedUrlsSql))
        {
            var shared = (long)(await command.ExecuteScalarAsync())!;
            Expect(shared == 0, $"{shared} URLs are more than one page's.");
        }
        // Every tree page without a placement has a drafted place with a key, under a parent that exists in the shared
        // draft's view (M14-A2, M14-A4: whatever happened to its drafts), and only those pages have one.
        await using (var command = connection.Command(Invariants.DraftPlacesSql))
        {
            await using var reader = await command.ExecuteReaderAsync();
            var broken = new List<string>();
            while (await reader.ReadAsync())
            {
                broken.Add($"{reader.GetGuid(0)}: {reader.GetString(1)}");
            }
            Expect(broken.Count == 0, $"Drafted places are wrong: {string.Join("; ", broken)}.");
        }
        // A layer's own mount is where its drafts put it: there is none without such a draft, and none is missing. (Concurrent writes may each
        // project what the other hasn't committed.)
        if (!_concurrent)
        {
            await using var command = connection.Command(Invariants.LayerMountsSql);
            await using var reader = await command.ExecuteReaderAsync();
            var stale = new List<string>();
            while (await reader.ReadAsync())
            {
                stale.Add($"{reader.GetString(1)} ({reader.GetString(2)}) in {reader.GetGuid(0)}");
            }
            Expect(stale.Count == 0, $"Layers' own mounts are wrong: {string.Join("; ", stale)}.");
        }
        // What a layer previews below a mount, also after concurrent rounds: whatever derives the routes below a mount holds
        // the layer's draft-routes lock until it commits (ADR 0022), so each sees what the other wrote.
        await CheckLayerStoriesAsync(connection);
        // The shared draft's tree shows every live unplaced page under its drafted parent (not at the top level).
        foreach (var (page, parent) in await UnplacedAsync(connection))
        {
            Expect((await TreeChildrenAsync(parent)).Contains(page), $"sites.tree doesn't show {page}, which isn't placed, under its drafted parent {parent?.ToString() ?? "(top)"}.");
        }
        // The shared draft's tree keeps the placed pages in their placements' order, its unplaced pages among them.
        foreach (var parent in await TreeParentsAsync(connection))
        {
            var placed = await PlacementChildrenAsync(connection, parent);
            var shown = (await TreeChildrenAsync(parent)).Where(placed.Contains).ToList();
            Expect(shown.SequenceEqual(placed), $"sites.tree shows the placed children of {parent} as [{string.Join(", ", shown)}], their placements [{string.Join(", ", placed)}].");
        }
        // entries.find's sort keys follow renames, moves, unpublishes, deletes and restores.
        await using (var command = connection.Command(connection.Of(Invariants.FindKeysSql, SqliteChecks.FindKeys)))
        {
            command.Bind(await AllEntriesAsync(connection));
            var stale = (long)(await command.ExecuteScalarAsync())!;
            Expect(stale == 0, $"{stale} find key rows differ from what they derive from.");
        }
        await Invariants.CheckSortKeysAsync(connection);

        var placements = new Dictionary<Guid, (Guid? Parent, string TreePath)>();
        await using (var command = connection.Command($"SELECT entry_id, parent_id, tree_path FROM aronia.placements WHERE site_id = '{site}'"))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                placements[reader.GetGuid(0)] = (reader.IsDBNull(1) ? null : reader.GetGuid(1), reader.GetString(2));
            }
        }

        // Visibility (M20-A): every live document carries its entry's effective visibility, which is its own and, for a
        // placed page, its parent's (the test model's types have no minimum).
        var visibility = new Dictionary<Guid, (string Own, string Effective)>();
        await using (var command = connection.Command("SELECT id, visibility, effective_visibility FROM aronia.entries"))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                visibility[reader.GetGuid(0)] = (reader.GetString(1), reader.GetString(2));
            }
        }
        await using (var command = connection.Command($"SELECT entry_id, locale, visibility FROM aronia.published_documents WHERE site_id = '{site}'"))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                var (entry, locale, shown) = (reader.GetGuid(0), reader.GetString(1), reader.GetString(2));
                var (own, effective) = visibility[entry];
                Expect(shown == effective, $"The live document of {entry} in {locale} carries '{shown}', its entry's effective visibility is '{effective}'.");
                var expected = VisibilityRule.Parse(own);
                if (placements.TryGetValue(entry, out var placed) && placed.Parent is { } parent)
                {
                    expected = expected.And(VisibilityRule.Parse(visibility[parent].Effective));
                }
                Expect(effective == expected.Encoded, $"{entry}'s effective visibility is '{effective}'; its own ('{own}') and its parent's give '{expected.Encoded}'.");
            }
        }

        // An entry that went keeps the effective visibility it was last live with, whatever took it down or is done to it since.
        var liveNow = new HashSet<Guid>();
        await using (var command = connection.Command("SELECT DISTINCT entry_id FROM aronia.published_documents"))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                liveNow.Add(reader.GetGuid(0));
            }
        }
        foreach (var (entry, (_, effective)) in visibility)
        {
            if (liveNow.Contains(entry))
            {
                _lastVisibility[entry] = effective;
            }
            else if (!_concurrent && _lastVisibility.TryGetValue(entry, out var last))
            {
                Expect(effective == last, $"{entry} was last live with the effective visibility '{last}', and has '{effective}' since it went.");
            }
        }

        foreach (var locale in _locales)
        {
            // Every canonical route with its full path, and every live page (a published document) with its slug.
            var routes = new List<(Guid Entry, string Path, string? AnchorKey)>();
            await using (var command = connection.Command(
                $"""
                SELECT r.entry_id, CASE WHEN a.id IS NULL THEN r.path WHEN a.path = '/' THEN '/' || r.path ELSE a.path || '/' || r.path END, r.anchor_key
                FROM aronia.routes r LEFT JOIN aronia.routes a ON a.id = r.anchor_route_id
                WHERE r.kind = 'canonical' AND r.site_id = '{site}' AND r.locale = '{locale}'
                """))
            await using (var reader = await command.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    routes.Add((reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
                }
            }
            var live = new Dictionary<Guid, (string Type, string Slug)>();
            await using (var command = connection.Command(
                $"SELECT entry_id, type, doc->'fields'->>'slug' FROM aronia.published_documents WHERE site_id = '{site}' AND locale = '{locale}' AND type IN ('landingPage', 'article', 'story')"))
            await using (var reader = await command.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    live[reader.GetGuid(0)] = (reader.GetString(1), reader.GetString(2));
                }
            }
            // Unique canonical paths, also across anchors.
            foreach (var group in routes.GroupBy(r => r.Path).Where(g => g.Count() > 1))
            {
                throw new PropertyFailure($"'{group.Key}' is canonical in {locale} for {string.Join(", ", group.Select(r => r.Entry))}.");
            }
            // Exactly one canonical route per live page, and none for a page that isn't live.
            foreach (var (entry, _) in live)
            {
                Expect(routes.Count(r => r.Entry == entry) == 1, $"The live page {entry} has, in {locale}, {routes.Count(r => r.Entry == entry)} canonical routes.");
            }
            foreach (var route in routes)
            {
                Expect(live.ContainsKey(route.Entry), $"The route '{route.Path}' belongs to {route.Entry}, which isn't live.");
            }
            var paths = routes.ToDictionary(r => r.Entry, r => r.Path);

            // The path is the one the pattern gives.
            foreach (var (entry, (type, slug)) in live)
            {
                string expected;
                if (type is "landingPage" or "article")
                {
                    Expect(placements.TryGetValue(entry, out var placement), $"The live page {entry} has no placement.");
                    if (placement.Parent is { } parent)
                    {
                        Expect(paths.ContainsKey(parent) && placements.ContainsKey(parent), $"The parent {parent} of the live page {entry} isn't live.");
                        expected = (paths[parent] == "/" ? "" : paths[parent]) + "/" + slug;
                        Expect(placement.TreePath == placements[parent].TreePath + "/" + entry, $"The tree path of {entry} doesn't extend its parent's.");
                    }
                    else
                    {
                        expected = "/";
                        Expect(placement.TreePath == entry.ToString(), $"The root {entry} has the tree path {placement.TreePath}.");
                    }
                }
                else if (type == "story" && !_prefixStories)
                {
                    var mountPage = await NewsPageAsync(connection);
                    Expect(mountPage is { } m && paths.ContainsKey(m), $"The live story {entry} has no live mount page.");
                    expected = (paths[mountPage!.Value] == "/" ? "" : paths[mountPage.Value]) + "/2027/" + slug;
                }
                else
                {
                    // A story below a category reference prefix: its path is checked by canonical uniqueness and by resolve.
                    expected = paths[entry];
                }
                Expect(paths[entry] == expected, $"The page {entry} is at '{paths[entry]}' in {locale}, but its pattern gives '{expected}'.");
            }

            if (!_concurrent)
            {
                await CheckLayerRoutesAsync(connection, locale, placements, live, paths);
            }

            // Resolve finds every live page at its path, and every redirect leads to a live page's URL or reports it gone.
            foreach (var (entry, path) in paths)
            {
                var resolved = await ResolveAsync(path, locale);
                Expect(resolved.Status == HttpStatusCode.OK && (string?)resolved.Json?["entry"]?["id"] == entry.ToString(),
                    $"Resolving '{path}' in {locale} didn't give {entry}: {resolved.Json}");
            }
            var redirects = new List<(string Path, string Kind)>();
            await using (var command = connection.Command(
                $"SELECT DISTINCT path, kind FROM aronia.routes WHERE kind IN ('redirect', 'prefixRedirect') AND site_id = '{site}' AND locale = '{locale}'"))
            await using (var reader = await command.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    redirects.Add((reader.GetString(0), reader.GetString(1)));
                }
            }
            // Every page and redirect address is asked as it is and in the other letter case, following every redirect
            // until it ends at a page, a gone or missing answer, or another host, within a few hops and never in a loop.
            var addresses = new HashSet<string>(StringComparer.Ordinal);
            foreach (var path in paths.Values)
            {
                addresses.Add(path);
                addresses.Add(path.ToUpperInvariant());
                addresses.Add(path.ToLowerInvariant());
            }
            foreach (var (path, kind) in redirects)
            {
                addresses.Add(path);
                addresses.Add(path.ToUpperInvariant());
                addresses.Add(path.ToLowerInvariant());
                if (kind == "prefixRedirect")
                {
                    var below = path == "/" ? "/a" : path + "/a";
                    addresses.Add(below);
                    addresses.Add(below.ToUpperInvariant());
                    addresses.Add(below.ToLowerInvariant());
                }
            }
            foreach (var address in addresses)
            {
                var at = address;
                var atLocale = locale;
                var seen = new HashSet<(string Locale, string Path)> { (atLocale, RoutePaths.Normalize(at) ?? at) };
                for (var hop = 0; ; hop++)
                {
                    var resolved = await ResolveAsync(at, atLocale);
                    if (resolved.Status == HttpStatusCode.NotFound)
                    {
                        break;
                    }
                    Expect(resolved.Status == HttpStatusCode.OK, $"Resolving '{at}' in {atLocale} (from '{address}') answered {(int)resolved.Status}.");
                    var kind = (string?)resolved.Json?["kind"];
                    if (kind is "entry" or "gone")
                    {
                        break;
                    }
                    var location = (string?)resolved.Json?["location"];
                    Expect(kind == "redirect" && location is not null, $"Resolving '{at}' in {atLocale} gave {resolved.Json}.");
                    location ??= "";
                    if (location.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || location.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }
                    var next = RoutePaths.Normalize(location) ?? location;
                    var nextLocale = (string?)resolved.Json?["locale"] ?? atLocale;
                    Expect(seen.Add((nextLocale, next)) && hop < 6, $"The redirect '{address}' in {locale} loops at '{location}' in '{nextLocale}'.");
                    at = location;
                    atLocale = nextLocale;
                }
            }

            // Pages not live here but in a fallback locale are served at the locale's fallback routes, which resolve
            // to them (a canonical route at the same path wins); a path means nothing without its locale.
            var fallbacks = new List<(Guid Entry, string Path)>();
            await using (var command = connection.Command(
                $"""
                SELECT r.entry_id, CASE WHEN a.id IS NULL THEN r.path WHEN a.path = '/' THEN '/' || r.path ELSE a.path || '/' || r.path END
                FROM aronia.routes r LEFT JOIN aronia.routes a ON a.id = r.anchor_route_id
                WHERE r.kind = 'fallback' AND r.site_id = '{site}' AND r.locale = '{locale}'
                """))
            await using (var reader = await command.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    fallbacks.Add((reader.GetGuid(0), reader.GetString(1)));
                }
            }
            // The page actually served at each address: canonical routes win over fallback routes, and among fallback
            // routes the oldest entry wins (as resolve picks).
            var served = new Dictionary<string, Guid>(StringComparer.Ordinal);
            foreach (var (entry, address) in paths)
            {
                served[address] = entry;
            }
            foreach (var group in fallbacks.GroupBy(f => f.Path))
            {
                if (!served.ContainsKey(group.Key))
                {
                    served[group.Key] = group.OrderBy(f => f.Entry.ToString(), StringComparer.Ordinal).First().Entry;
                }
            }
            foreach (var ((oldLocale, oldPath), entry) in _servedBefore.Where(f => f.Key.Locale == locale).ToList())
            {
                if (served.ContainsKey(oldPath))
                {
                    continue;
                }
                var nowPath = paths.TryGetValue(entry, out var canonical) ? canonical : fallbacks.Where(f => f.Entry == entry).Select(f => f.Path).Order(StringComparer.Ordinal).FirstOrDefault();
                if (nowPath is null)
                {
                    continue;
                }
                var moved = await ResolveAsync(oldPath, locale);
                Expect(moved.Status == HttpStatusCode.OK && (string?)moved.Json?["kind"] == "redirect" && (string?)moved.Json?["location"] == nowPath
                        && (int?)moved.Json?["status"] == 301,
                    $"The old served address '{oldPath}' of {entry} in {locale} answered {(int)moved.Status} {moved.Json?.ToJsonString()}, not a redirect to its current address '{nowPath}'.");
            }
            foreach (var (entry, path) in fallbacks)
            {
                Expect(!live.ContainsKey(entry), $"The page {entry}, live in {locale}, also has a fallback route there ('{path}').");
                foreach (var address in new[] { path, path.ToUpperInvariant(), path.ToLowerInvariant() }.Distinct(StringComparer.Ordinal))
                {
                    var at = address;
                    var atLocale = locale;
                    var seen = new HashSet<(string Locale, string Path)> { (atLocale, RoutePaths.Normalize(at) ?? at) };
                    for (var hop = 0; ; hop++)
                    {
                        var followed = await ResolveAsync(at, atLocale);
                        if (followed.Status == HttpStatusCode.NotFound)
                        {
                            break;
                        }
                        Expect(followed.Status == HttpStatusCode.OK, $"Resolving the fallback '{at}' in {atLocale} answered {(int)followed.Status}.");
                        var kind = (string?)followed.Json?["kind"];
                        if (kind is "entry" or "gone")
                        {
                            break;
                        }
                        var location = (string?)followed.Json?["location"];
                        Expect(kind == "redirect" && location is not null, $"Resolving the fallback '{at}' in {atLocale} gave {followed.Json}.");
                        location ??= "";
                        if (location.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || location.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        {
                            break;
                        }
                        var next = RoutePaths.Normalize(location) ?? location;
                        var nextLocale = (string?)followed.Json?["locale"] ?? atLocale;
                        Expect(seen.Add((nextLocale, next)) && hop < 6, $"The fallback '{address}' in {locale} loops at '{location}' in '{nextLocale}'.");
                        at = location;
                        atLocale = nextLocale;
                    }
                }
                var resolved = await ResolveAsync(path, locale);
                var shown = (string?)resolved.Json?["entry"]?["id"];
                if ((string?)resolved.Json?["kind"] == "redirect")
                {
                    // Redirect mode: the fallback route goes to the fallback locale's canonical address.
                    var target = (string?)resolved.Json?["location"];
                    var targetLocale = (string?)resolved.Json?["locale"] ?? locale;
                    var reached = target is null ? resolved : await ResolveAsync(target, targetLocale);
                    shown = reached.Status == HttpStatusCode.OK ? (string?)reached.Json?["entry"]?["id"] : null;
                }
                // Two pages below different parents can get one fallback path (a parent hidden by a page at its own): the older is served.
                var expected = routes.Where(r => r.Path == path).Select(r => r.Entry.ToString()).FirstOrDefault()
                    ?? fallbacks.Where(f => f.Path == path).Select(f => f.Entry.ToString()).Min(StringComparer.Ordinal);
                Expect(resolved.Status == HttpStatusCode.OK && shown == expected,
                    $"Resolving the fallback route '{path}' of {entry} in {locale} gave {(int)resolved.Status}: {resolved.Json}");
            }
            foreach (var (path, entry) in served)
            {
                _servedBefore[(locale, path)] = entry;
            }
        }
    }

    /// <summary>
    /// Every live story below the published mount that a layer moves or clears, and that the layer doesn't draft, previews in
    /// that layer where publishing the layer would put it: below the layer's mount, or nowhere when the layer clears it.
    /// </summary>
    private async Task CheckLayerStoriesAsync(TestDb connection)
    {
        var stories = new List<(Guid Layer, string Locale, string Mount, Guid Story, string Published, string Relative)>();
        await using (var command = connection.Command($"""
            SELECT m.layer_id, m.locale, m.path, r.entry_id, a.path, r.path FROM aronia.draft_routes m
            JOIN aronia.routes a ON a.kind = 'mount' AND a.site_id = m.site_id AND a.locale = m.locale AND a.anchor_key = m.anchor_key
            JOIN aronia.routes r ON r.anchor_route_id = a.id AND r.kind = 'canonical'
            JOIN aronia.entries e ON e.id = r.entry_id AND e.lifecycle = 'active'
            WHERE m.kind = 'mount' AND m.site_id = '{site}'
              AND (m.layer_id = $1 OR EXISTS (SELECT 1 FROM aronia.changesets c WHERE c.id = m.layer_id AND c.state = 'open'))
              AND NOT EXISTS (SELECT 1 FROM aronia.draft_documents d WHERE d.entry_id = r.entry_id AND d.layer_id = m.layer_id)
            UNION
            SELECT s.layer_id, a.locale, '', r.entry_id, a.path, r.path FROM aronia.draft_documents s
            JOIN aronia.routes a ON a.kind = 'mount' AND a.site_id = s.site_id AND a.locale = s.locale AND a.anchor_key = 'mount:settings.newsPage'
            JOIN aronia.routes r ON r.anchor_route_id = a.id AND r.kind = 'canonical'
            JOIN aronia.entries e ON e.id = r.entry_id AND e.lifecycle = 'active'
            WHERE s.type = 'settings' AND s.site_id = '{site}' AND NOT s.tombstone AND s.doc -> 'fields' -> 'newsPage' ->> 'id' IS NULL
              AND (s.layer_id = $1 OR EXISTS (SELECT 1 FROM aronia.changesets c WHERE c.id = s.layer_id AND c.state = 'open'))
              AND NOT EXISTS (SELECT 1 FROM aronia.draft_documents d WHERE d.entry_id = r.entry_id AND d.layer_id = s.layer_id)
            """))
        {
            command.Bind(Guid.Empty);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                stories.Add((reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetGuid(3), reader.GetString(4), reader.GetString(5)));
            }
        }
        static string Below(string mount, string relative) => mount == "/" ? "/" + relative : mount + "/" + relative;
        var tokens = new Dictionary<Guid, string>();
        foreach (var (layer, locale, mount, story, published, relative) in stories)
        {
            if (!tokens.TryGetValue(layer, out var token))
            {
                var (status, json) = await SendAsync(HttpMethod.Post, "preview-tokens", layer == Guid.Empty
                    ? new JsonObject { ["site"] = site, ["shared"] = true }
                    : new JsonObject { ["site"] = site, ["shared"] = false, ["changesets"] = new JsonArray(layer.ToString()) });
                Expect(status == HttpStatusCode.Created, $"making a preview token for {layer}: {json}");
                tokens[layer] = token = (string)json!["secret"]!;
            }
            async Task<string?> AtAsync(string path)
            {
                var (status, json) = await QueryAsync($"sites/{site}/resolve?path={Uri.EscapeDataString(path)}&locale={locale}", token);
                return status == HttpStatusCode.OK && (string?)json?["kind"] == "entry" ? (string?)json["entry"]!["id"] : null;
            }
            if (mount.Length == 0)
            {
                Expect(await AtAsync(Below(published, relative)) != story.ToString(),
                    $"The story {story} previews at its published path {Below(published, relative)} in {layer} ({locale}), which clears the mount.");
            }
            else
            {
                // Another page the layer drafts at the same path takes it there (publishing the layer would refuse the two).
                Expect(await AtAsync(Below(mount, relative)) == story.ToString() || await TakenAsync(connection, layer, locale, Below(mount, relative), story),
                    $"The story {story} doesn't preview at {Below(mount, relative)} in {layer} ({locale}), below the layer's mount (published at {published}).");
            }
        }
    }

    /// <summary>
    /// A layer's tree page routes are what publishing the layer would give (#195): each page drafted there is at its
    /// parent's path in the layer and its slug there, and each published page it doesn't draft is at its published path,
    /// or, when a page above it moves in the layer, at the path that gives, in a route derived there. The parent's path in a
    /// layer is the same, from the top. Layers that delete or unpublish a page are left out (publishing them may be refused),
    /// and so is a page whose parent has no path in the layer.
    /// </summary>
    private async Task CheckLayerRoutesAsync(TestDb connection, string locale, Dictionary<Guid, (Guid? Parent, string TreePath)> placements,
        Dictionary<Guid, (string Type, string Slug)> live, Dictionary<Guid, string> paths)
    {
        var drafted = new Dictionary<(Guid Layer, Guid Entry), (Guid? Parent, string? Slug)>();
        var removing = new HashSet<Guid>();
        await using (var command = connection.Command(
            $"""
            SELECT layer_id, entry_id, CASE WHEN tombstone THEN 1 ELSE 0 END, doc->'fields'->>'slug', doc->'sys'->>'parent', type
            FROM aronia.draft_documents WHERE site_id = '{site}' AND locale = '{locale}'
            """))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                var layer = reader.GetGuid(0);
                if (Convert.ToInt64(reader.GetValue(2)) == 1)
                {
                    removing.Add(layer);
                }
                else if (reader.GetString(5) is "landingPage" or "article")
                {
                    drafted[(layer, reader.GetGuid(1))] = (reader.IsDBNull(4) ? null : Guid.Parse(reader.GetString(4)), reader.IsDBNull(3) ? null : reader.GetString(3));
                }
            }
        }
        var own = new Dictionary<(Guid Layer, Guid Entry), string>();
        var derived = new Dictionary<(Guid Layer, Guid Entry), string>();
        await using (var command = connection.Command(
            $"""
            SELECT r.layer_id, r.entry_id, CASE WHEN r.derived_from IS NULL THEN 0 ELSE 1 END, r.path
            FROM aronia.draft_routes r JOIN aronia.entries e ON e.id = r.entry_id
            WHERE r.site_id = '{site}' AND r.locale = '{locale}' AND r.kind = 'canonical' AND e.type IN ('landingPage', 'article')
            """))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                var key = (reader.GetGuid(0), reader.GetGuid(1));
                var into = Convert.ToInt64(reader.GetValue(2)) == 0 ? own : derived;
                var at = reader.GetString(3);
                Expect(at is "" or "/" || Aronia.Content.RoutePaths.Normalize(at) == at, $"{key.Item2} is at '{at}' in {key.Item1} ({locale}), which no request can ask for.");
                Expect(into.TryAdd(key, at), $"{key.Item2} has more than one {(into == own ? "own" : "derived")} route in {key.Item1} ({locale}).");
            }
        }
        // The pages each changeset moves or creates: where its own changes put them.
        var moves = new HashSet<(Guid Layer, Guid Entry)>();
        await using (var command = connection.Command("SELECT changeset_id, entry_id FROM aronia.changes WHERE kind IN ('move', 'create')"))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                moves.Add((reader.GetGuid(0), reader.GetGuid(1)));
            }
        }
        foreach (var layer in drafted.Keys.Select(k => k.Layer).Concat(own.Keys.Select(k => k.Layer)).Concat(derived.Keys.Select(k => k.Layer)).Distinct().Where(l => !removing.Contains(l)))
        {
            var memo = new Dictionary<Guid, string?>();
            var chain = new List<Guid>();
            string? PathIn(Guid entry, int depth)
            {
                if (memo.TryGetValue(entry, out var known))
                {
                    return known;
                }
                if (chain.IndexOf(entry) is var at0 and >= 0)
                {
                    // A loop of parents in the layer: its pages have no path there, and publishing it is refused. A changeset
                    // never records one itself (#211): only a later change outside it (a publish) closes one, so some page in it
                    // is where the layer's own moves and creates don't put it.
                    var loop = chain[at0..];
                    Expect(loop.Any(w => !moves.Contains((layer, w))),
                        $"{string.Join(" → ", loop)} are under each other in {layer} by its own moves and creates alone ({locale}).");
                    return null;
                }
                chain.Add(entry);
                (Guid? Parent, string? Slug)? at = drafted.TryGetValue((layer, entry), out var draft) ? draft
                    : paths.ContainsKey(entry) && live.TryGetValue(entry, out var published) && placements.TryGetValue(entry, out var placement) ? (placement.Parent, published.Slug)
                    : null;
                string? path = null;
                if (at is { Parent: null })
                {
                    path = "/";
                }
                else if (at is { Parent: { } parent, Slug: { } slug } && PathIn(parent, depth + 1) is { } above)
                {
                    path = (above == "/" ? "" : above) + "/" + slug;
                }
                chain.RemoveAt(chain.Count - 1);
                return memo[entry] = path;
            }
            foreach (var (key, _) in drafted.Where(d => d.Key.Layer == layer))
            {
                if (PathIn(key.Entry, 0) is { } expected)
                {
                    Expect(own.GetValueOrDefault(key) == expected,
                        $"{key.Entry}, drafted in {layer}, is at '{own.GetValueOrDefault(key)}' there in {locale}; its parent's path and its slug there give '{expected}'.");
                }
            }
            foreach (var (entry, published) in paths.Where(p => live.TryGetValue(p.Key, out var l) && l.Type is "landingPage" or "article" && !drafted.ContainsKey((layer, p.Key))))
            {
                if (PathIn(entry, 0) is not { } expected)
                {
                    continue;
                }
                var shown = derived.GetValueOrDefault((layer, entry));
                Expect(expected == published ? shown is null : shown == expected,
                    $"{entry}, published at '{published}' and not drafted in {layer}, has the derived route '{shown}' there in {locale}; the pages above it there give '{expected}'.");
            }
        }
    }

    /// <summary>Whether another entry has its own route at a path in a layer.</summary>
    private async Task<bool> TakenAsync(TestDb connection, Guid layer, string locale, string path, Guid entry)
    {
        await using var command = connection.Command(
            $"SELECT count(*) FROM aronia.draft_routes WHERE layer_id = $1 AND site_id = '{site}' AND locale = $2 AND path = $3 AND entry_id <> $4 AND kind = 'canonical' AND derived_from IS NULL");
        command.Bind(layer);
        command.Bind(locale);
        command.Bind(path);
        command.Bind(entry);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) > 0;
    }

    /// <summary>The active tree pages without a placement whose drafted parent is active (or the top level), with that parent.</summary>
    private async Task<List<(Guid Page, Guid? Parent)>> UnplacedAsync(TestDb connection)
    {
        await using var command = connection.Command($"""
            SELECT dp.entry_id, dp.parent_id FROM aronia.draft_places dp JOIN aronia.entries e ON e.id = dp.entry_id
            WHERE e.lifecycle = 'active' AND e.site_id = '{site}' AND NOT EXISTS (SELECT 1 FROM aronia.placements p WHERE p.entry_id = dp.entry_id)
              AND (dp.parent_id IS NULL OR EXISTS (SELECT 1 FROM aronia.entries pe WHERE pe.id = dp.parent_id AND pe.lifecycle = 'active'))
            """);
        var rows = new List<(Guid, Guid?)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetGuid(1)));
        }
        return rows;
    }

    /// <summary>The live tree pages that have placed children (and null for the top level when it has any).</summary>
    private async Task<List<Guid?>> TreeParentsAsync(TestDb connection)
    {
        await using var command = connection.Command(
            $"SELECT DISTINCT p.parent_id FROM aronia.placements p JOIN aronia.entries e ON e.id = p.entry_id WHERE p.site_id = '{site}' AND e.lifecycle = 'active'");
        var parents = new List<Guid?>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            parents.Add(reader.IsDBNull(0) ? null : reader.GetGuid(0));
        }
        return parents;
    }

    private async Task<Guid?> NewsPageAsync(TestDb connection)
    {
        if (_settings is null)
        {
            return null;
        }
        await using var command = connection.Command(
            $"SELECT doc->'fields'->'newsPage'->>'id' FROM aronia.published_documents WHERE entry_id = $1 AND site_id = '{site}'");
        command.Bind(_settings.Value);
        return await command.ExecuteScalarAsync() is string id ? Guid.Parse(id) : null;
    }

    /// <summary>
    /// Resolves a path as a reader in every group; first as nobody, who gets only what is public there and is told a
    /// members-only page is restricted (never a 404, and never its content).
    /// </summary>
    private async Task<(HttpStatusCode Status, JsonNode? Json)> ResolveAsync(string path, string locale)
    {
        var url = $"sites/{site}/resolve?path={Uri.EscapeDataString(path)}&locale={locale}";
        var anonymous = await QueryAsync(url, null);
        var member = await QueryAsync(url, _reader);
        if (member.Status == HttpStatusCode.OK && (string?)member.Json?["kind"] == "entry")
        {
            var effective = VisibilityRule.Parse((string?)(await ScalarAsync($"SELECT effective_visibility FROM aronia.entries WHERE id = '{(string)member.Json!["entry"]!["id"]!}'")));
            Expect(effective.IsPublic
                    ? anonymous.Status == HttpStatusCode.OK && (string?)anonymous.Json?["entry"]?["id"] == (string?)member.Json["entry"]!["id"]
                    : anonymous.Status == HttpStatusCode.Unauthorized && (string?)anonymous.Json?["reason"] == "restricted",
                $"Resolving '{path}' in {locale} as nobody answered {(int)anonymous.Status} for a page whose effective visibility is '{effective.Encoded}': {anonymous.Json}");
        }
        return member;
    }

    private async Task<(HttpStatusCode Status, JsonNode? Json)> QueryAsync(string url, string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        using var response = await host.Query.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text));
    }

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var connection = await TestDb.OpenAsync(host.ConnectionString);
        await using var command = connection.Command(sql);
        return await command.ExecuteScalarAsync();
    }
}
