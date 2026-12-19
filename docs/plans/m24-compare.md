# M24: comparing a changeset on its pages

For those who build M24. What it is for the admin is in [13](../spec/13-admin.md#comparing-on-the-pages-m24), the protocol's side in
[07](../spec/07-frontend.md#comparing-two-frames-m24), the tokens and the new read in [06](../spec/06-api.md#comparing-a-changeset-m24), the
read source in [03](../spec/03-content-model.md#preview) and [05](../spec/05-storage.md#read-model-query-api), the phases in
[12](../spec/12-roadmap.md#comparing-a-changeset-on-its-pages-m24). Decided with the repository owner after a review of three clickable
prototypes (direction A of the three). The [spikes](#spikes) have run, and what they found is folded in below.

**Status.** M24-A is built. M24-A1: published-only preview tokens (item 1), the slot state per frame in `window.name` (item 7),
the `compare` feature in the overlay and in the admin's channel (item 8), and the static flag for pictures of pages (`static=1`,
item 9). M24-A2: the compare route for open changesets in the admin (`packages/admin/src/pages/compare`; as built in
[13](../spec/13-admin.md#comparing-on-the-pages-m24)), with `E2E_ONLY=m24`. M24-B1, the core of M24-B, is built: the stored version
overlay on both providers ([ADR 0037](../adr/0037-a-stored-version-overlay-for-published-changesets.md)), `preview.createToken`'s
`versions`, `changesets.compare`, `previews.pruneOverlays`, and `PreviewSession.versions`; see *As built (M24-B1)* below. M24-B2, the admin's published compare, is built: as built in
[13](../spec/13-admin.md#comparing-on-the-pages-m24), with `changesets.compare`'s `publishedBy` and `changedAgain.by` as names and
`entries.diff`'s `none`. M24-B is done. M24-C is built (as built in [13](../spec/13-admin.md#comparing-on-the-pages-m24)): rich text
diffed inline, thumbnails in diffs, pictures of pages on the changeset's page, Home's Recently published, the demonstration's
`compare` scene; M24 is done.

## What it is

A changeset's page shows its changes field by field. A reviewer of someone else's work (often an agent's) wants to see what the
site will look like, and what it looked like before. M24 adds a full-screen **compare** route to the admin,
`/admin/changesets/{id}/compare`:

- **Two preview frames side by side**, "before" and "after", scrolling together. The pages differ in length, so scrolling is
  anchored on the changed regions, not on pixels. The changed entries' regions are outlined in both (after: solid, in the
  changeset teal; before: dashed, in the attention amber), each outline labelled with its entry.
- **Below about 1100 px wide, flip mode**: one frame, a Before/After toggle (key F). A Desktop/Phone width switch in the bar.
- **A rail on the left**: the changeset's entries, each with a **Reviewed** tick, and a progress bar over them. For the selected
  entry, the pages it shows on: its own address, and the pages that use it one step out (`entries.whereUsed`: an author on the
  article pages), with "used by N entries without a page" for the rest. Picking a page loads it in both frames.
- **A drawer below** with the selected entry's field changes: the changeset page's `FieldDiff` as it is (M24-C improves it).
- **Approve and Reject** in the top bar for a changeset in review, with the decision flow the changeset page has (a comment,
  step-up).
- **Ways in**: **Compare on pages** on the changeset page and in each entry's diff; in M24-C, small before and after pictures per
  entry on the changeset page and a Home panel, **Recently published**, with Compare.

The author checking their own work before publishing uses the same page.

## Semantics

- **An open changeset** (open, in review, approved, scheduled or failed): before is what is published now, read through a new
  **published-only** preview token; after is the changeset's preview stack, as the pane shows it today.
- **A published changeset** (what `aronia seed` leaves: `plans.apply` puts the plan in a named changeset that is kept as
  `published`) is compared as a **version overlay** on today's site. After: the changeset's entries at the versions it published.
  Before: those entries at the versions they replaced. Everything else as it is today. It is exact for a recent publish and drifts
  slowly as the rest of the site changes.
  - An entry published again since is flagged ("changed again since, by …, at …"); after still shows the version this changeset
    published.
  - It overlays content, not addresses. Every overlaid page answers at today's path on both sides, so a page the changeset moved or
    renamed opens at today's address, with a note naming the old one. A page the changeset took down answers at its last path in the
    route history; an entry it created has no route on the before side (its before answers 404). Tree pages keep their published
    places; a page the changeset unpublished takes its drafted place.
  - A page the changeset created shows a placeholder on the before side; one it deleted or unpublished, on the after side.
  - If the replaced version is missing (a synced or restored database), that entry's before side shows it as published, with a
    note. `versions.prune` removes only checkpoints, so this is rare; nothing is designed around it.
- **What both sides don't undo**, said in the bar and in `changesets.compare`:
  - visibility is today's effective visibility on both sides; a visibility change the changeset made isn't undone before;
  - the frames read as previews do, as a reader admitted to every group, so members-only content shows, as in any preview;
  - vector search leaves overlaid entries out (full-text search has them);
  - a reference shown only through a stub's title (a byline) carries no mark, so it can't be outlined.
- Out of scope: direct publishes without a changeset, abandoned changesets (no compare), comments on an entry or a field.
- **Reviewed ticks** are kept in the browser (`localStorage`, `aronia:reviewed:{user}:{changeset}`, per person and changeset), each
  keyed to the entry's fingerprint: the parts' revisions for an open changeset, the after versions' ids for a published one, so an
  edit clears that entry's tick and no other. They are a reviewer's own notes on their progress, not a decision: the host never
  stores them, and an approval stays the only stored decision. Signing out forgets them, as it does the recent entries
  (`model/recent.ts`).

## What the code has (from a reading of it and the spikes)

1. **A published-only read is the published source with preview behaviour.** An empty `StackSource([])` reads as published
   everywhere, but the spike measured listings about 20 times slower on Postgres than an anonymous read (the stack relation's
   `UNION ALL` keeps the sorted index from being used). So a published-only token reads `PublishedSource`, and the scope carries what
   makes it a preview: `private, no-store`, the preview reader (every visibility admitted, as a stack's reader is) and stega marks.
   `ReadScope.Preview` stops being `Source is StackSource` (`src/Aronia.Core/Query/QueryEngine.cs:57`) and becomes the scope's own
   flag. `CreatePreviewTokenHandler` (`src/Aronia.Core/Operations/Tokens/TokenOperations.cs`) refuses an empty stack today
   (`usage`/`badInput`); it gains `published: true`, exclusive with `changesets` and `shared`.
2. **A version overlay is stored, not built per request.** Built per request it cost, on Postgres with 20 000 pages, 6, 18 and
   157 ms a page resolve and 17, 25 and 105 ms a listing for 1, 50 and 500 overlaid entries (anonymous: 2.2 and 1.6 ms), growing
   linearly; caching the build saved little, since the cost is shipping the overlay into each statement. So it is written once per
   (changeset, side, site, schema hash) into tables of its own shaped like `draft_documents` and `draft_routes` (with tree places),
   under a layer id derived from that key, and a read joins it through their indexes as it joins a layer.
   `Aronia:Query:OverlayLimit` doesn't apply to it. That is a system-schema change in both providers (a migration in each
   `Migrations` folder, after which older versions refuse the database; a row in SQLite's `Statistics.cs` for each new index), and
   ADR 0037's subject. The source is a `StackSource` with that one derived layer and `Versions: VersionPin(changeset, side)`, so every
   switch on `StackSource`, `RouteSql`, trees and references keeps working. A `VersionOverlayBuilder` (beside
   `StackOverlayBuilder`, `src/Aronia.Core/Operations/Entries/`) writes it:
   - after: `IContentStore.GetChangesetPublishedVersionsAsync`;
   - before: each after version's parent whose kind is `published` (`ParentVersionIds` also holds the layer's last checkpoint,
     `Publisher.cs` where the version is written); none means the changeset created the part;
   - parts the changeset unpublished or deleted: from the `changeset.published` event's payload, with
     `GetVersionAsOfAsync(entry, locale, publishedAt - 1 tick)` for the version they had.

   Documents are projected as publishing projects them, with `Publishing.BuildDocuments` (split out of `Publishing.ProjectAsync`),
   not `DraftProjection`, which writes a draft's status and times and no `alternates`; `sys.updatedAt` is the version's publish time.
   **Routes**: a row for every overlaid page at today's path; for a page the changeset took down, its last path in the route history
   (a new `IContentStore.GetRouteHistoryAsync`); none for an entry it created. **Trees**: overlaid ids count as overridden, the
   overlay's rows take their published sort key, and a page the changeset unpublished takes its place from `draft_places` when it has
   no placement (Postgres' `StackTreeAsync`, SQLite's `StackTree`).
3. **Both providers' stack SQL assumes a stack's entries are drafted in a layer.** The published branch of Postgres'
   `QuerySql.Relation` leaves out only rows a layer has (`NOT EXISTS` against `draft_documents`), and SQLite's
   `PreviewStack.Untouched` (`src/Aronia.Sqlite/PreviewStack.cs`, used by `QuerySql`, `SearchSql` and `TreeWalk`) does the same. The
   spike confirmed both need the overlay's anti-join, or each overlaid entry reads twice, as do `RouteSql.Effective`'s route branches.
   With 2 and 3, before and after matched a read taken before and after the publish in all 15 snapshot reads (resolve, entries,
   listings, references one and two steps out, the tree, routes, full-text search) on both providers.
4. **The stored overlay's removal (proposed; ADR 0037 decides).** `preview.createToken` with `versions` builds the overlay when it
   isn't stored for the applied schema hash (a write, on the CMS's host; a read never builds one, so a site-only host never writes),
   and stamps it with the token's creation; later tokens for the same key reuse it. *Decided otherwise in ADR 0037*: every token builds
   it again (no rule for when something it depends on changed; a build is about 0.1 ms an entry), and the job isn't destructive. It is derived and can always be built again, so
   removing it destroys nothing (proposed: not a destructive job). A daily job (`previews.pruneOverlays`) removes a stored overlay when the schema hash it was built
   for is no longer the applied one and no live token names it (tokens live at most 24 hours), or when no token was made for it in
   `Aronia:Preview:OverlayRetention` (7 days); removing a changeset removes its overlays. A token whose overlay was built for a schema
   hash no longer applied gets a typed problem on its reads (named with M24-B), and the admin makes a new token, which builds it again.
5. **No read describes a published changeset.** `changesets.diff` returns nothing once a changeset is published (its drafts are gone;
   `total` is 0), and `changesets.get` builds from drafts. A new read, `changesets.compare` (`GET /changesets/{changeset}/compare`,
   paged like the diff, `usage`/`badCursor` likewise; an abandoned changeset is refused), gives per entry its kind (`changed`,
   `created`, `deleted`, `unpublished`, `moved`), its parts with the before, after and current version ids, `changedAgain` (`by`,
   `at`), `beforeMissing`, and its own page (today's path and tree key, the old path when it was renamed, and for a page taken down
   its last path), and says once that the visibility shown is today's. For an open changeset it answers from the drafts as
   `changesets.get` does, so the admin reads one shape. The published drawer uses `entries.diff` from the before version to the after
   one, which exists.
6. **Tokens.** `preview.createToken` gains `published` and `versions: { changeset, side: before|after }` (only for a published
   changeset; anything else is a new `conflict`/`changesetNotPublished` in `ReasonCatalog`, beside `changesetNotOpen`).
   `GET /api/query/v1/preview` (`src/Aronia.AspNetCore/QueryEndpoints.cs`) answers the same fields, and `PreviewSession`
   (`packages/preview/src/server.ts`) gains them as optional; older adapters ignore them.
7. **Two frames in one tab need two slots, and a frame's slot state of its own.** The slots are the tab's slot plus `a` and `b`,
   and `usePreviewToken` (`packages/admin/src/editor/preview/frame.ts`) keys its tokens by kind. That isn't enough: two frames of one
   site in one tab share the site's `sessionStorage`, so in the spike frame A took frame B's slot. The bootstrap
   (`bootstrapScript` in `packages/preview/src/server.ts`) also writes its slot state to `window.name` (prefixed; one per frame, kept
   across navigation), and `readSlotState` (`slot.ts`) reads that first. Proven on one site, across sites with partitioned cookies
   (CHIPS), and with third-party cookies blocked. The selector cookie stays last writer wins, only for loads that name no slot.
   *After review:* a site on an older package keeps its slot state in `sessionStorage` only, so the admin loads a second frame of
   a site only once a first said `compare` (a static frame says it once too), shows an older one a side at a time and the
   pictures not at all, with a note to update; and since a tab now uses three slots (the pictures reuse `a` and `b`), the cap on
   slots per site went from eight to sixteen (about 2.2 KB of `Cookie` header; 07 says why).
8. **The protocol gains one additive feature, `compare`**, named in `aronia:ready`'s `features` (`PREVIEW_FEATURES` in
   `packages/preview/src/bridge.ts`), as M23's `open` was:
   - admin to page: `{ type: "aronia:outline", version, entries: [{ entry, paths? }], style: "solid" | "dashed", labels }`. The
     admin names only the changed paths (from the diff). Regions are found from `data-aronia` and stega marks, references rendered on
     other pages included (an author card on an article, article cards on a listing); a region inside an outlined one is dropped, and
     each entry gets one label. The outlines are a set of their own, apart from `aronia:highlight`, kept and drawn again after each
     render.
   - page to admin: `{ type: "aronia:scroll", version, anchors: [{ entry, path, occurrence, text, offset, height }], ratio }`, at
     most once per animation frame, and only within about 600 ms of the person's own wheel, touch, key or pointer gesture in that
     frame, so frames never echo each other. Anchors are every kind of region around a reference line about 30 % down the viewport
     (below sticky headers), changed or not: across it, the nearest above and below, and a few at doubling distances; `offset` is the
     signed pixels from the region's top to the line. A whole rich-text field is one region whose blocks' marks share its path, so a
     block is matched by `text`, a short fingerprint of its text; a region holding others carries none. (QA found the first cut,
     with anchors only near the line and `offset` a fraction clamped to 0..1, losing the distance to a region near the line: the
     follower jumped or stayed behind by hundreds of pixels wherever no region crossed the line.)
   - admin to page: `{ type: "aronia:scrollTo", version, anchors, ratio, entry? }`: the overlay maps the other page onto its own
     through the anchors it finds (same address and text, then same address and occurrence), a diff viewer's mapping: shared content
     at the same height, holding while the other side is in content only it has; else the ratio. At once (no smooth scrolling),
     applied again as the body resizes for about a second (late images), and no `aronia:scroll` for a scroll it made itself. With
     `entry`, it brings that entry's first outlined region into view instead (a pick in the admin's rail).

   A frame whose overlay doesn't name `compare` gets `aronia:highlight` of the selected entry instead, and the bar says its scrolling
   isn't synced. `bridge.ts`, the admin's `editor/preview/link.ts` and 07 change together; Razor (`packages/razor`) has it by being
   built again, and the React and Astro adapters re-export it.
9. **Pictures of pages are static frames.** A live frame cost about 10 MB of browser memory, 6 requests and 5 ms of host CPU, which
   is fine, but every frame holds `/__aronia/preview/stream` open, and on HTTP/1.1 Chromium allows 6 connections a host, shared by
   all the admin's tabs: from the sixth frame on, every further request to the site stalled. So the changeset page's pictures load
   with a flag that tells the bridge to open no stream and no overlay, lazily, with at most about 3 pairs live. The compare route
   itself holds 2 streams, which is fine; many admin tabs on one site over HTTP/1.1 are the risk.

## Spikes

Run before M24-A; their code isn't merged, only what they found.

1. **The overlay's anti-join and its cost.** Needed on both providers. An empty stack as the published-only source was correct but
   made listings about 20 times slower on Postgres (32.7 ms against 1.6 ms for an anonymous listing over 20 000 pages), hence item 1.
   A version overlay built per request grew linearly with its entries (above), hence the stored overlay in item 2.
2. **A page's documents from stored versions.** Four fixes found (publishing's projection, routes from today and the route history,
   tree places, the anti-join); with them 15 of 15 snapshot reads matched on both providers. The gaps under Semantics are what it
   didn't close.
3. **Two preview slots side by side in Chromium.** Partitioned cookies hold; shared `sessionStorage` didn't (item 7). Scrolling on
   anchors with text fingerprints kept two article pages of different lengths aligned through rich text, a fact box and the author
   card; outlines found references on other pages (item 8).
4. **Live mini-frames as pictures.** 24 frames cost about 230 MB of browser memory and 144 requests; the limit is connections, not
   memory (item 9).

ADR 0037 records the stored version overlay: its tables, the derived layer id, how it is joined, and when it is removed.

## Phases

Each ends with a verifier whose findings go into the next.

- **M24-A, comparing an open changeset.** In two steps: M24-A1 (built) the core and protocol pieces (published-only tokens, the
  slot state per frame, the `compare` feature and the static flag), M24-A2 (built) the route and what it shows. Published-only preview tokens (the published source with preview behaviour on the scope);
  slot state per frame in `window.name`; the `compare` feature in the overlay and the admin; the
  compare route for open changesets with two frames, flip mode and the width switch; the rail (the entry's own page and where it is
  used); the reviewed ticks in the browser; the drawer as the changeset page has it; Approve and Reject from the top bar; **Compare
  on pages** on the changeset page and in each entry's diff; stories, en and nb, axe.
- **M24-B, comparing a published changeset.** The stored version overlay in the core on both providers (ADR 0037): the system schema's
  new tables in both `Migrations` folders and SQLite's `Statistics.cs`, the builder, the anti-joins, routes and tree places, and the
  pruning job; its property test: before
  equals a read taken before the publish, and after equals the published read while nothing else has published; `changesets.compare`
  (its tests, the OpenAPI document and the typed client regenerated); the published compare with its
  notes (changed again since, moved, before missing, today's visibility) and placeholders (created, deleted, unpublished).
  *As built (M24-B1)*: everything above but the admin's published compare. Decided while building it, beyond ADR 0037: each side's
  versions are replayed from the entries' publication events in log order (`PublicationHistory`), because a version's parents and
  times missed a part taken down before the changeset published it again, an entry deleted before it restored it, and two publishes
  at the same instant (the property in `QueryProperties` found all three); `changesets.compare` lists entries in id order and, for an
  open changeset, the parts its drafts touch; a stale token is `conflict`/`previewOutdated`. Tests: `VersionOverlayTests` (the 15
  snapshot reads, a moved page, changed again, a missing version, refusals, outdated tokens, the job), the overlay sides in
  `QueryProperties`' stack property, `SiteOnlyDatabaseTests`, and `VersionOverlayBenchmark` ([docs/perf/m24-overlay.md](../perf/m24-overlay.md)).
- **M24-C, ways in and better diffs.** Rich text diffed inline (by word, within paired blocks); images as thumbnails in diffs; small
  before and after pictures per entry on the changeset page (static frames with no stream and no overlay, lazy, at most about 3
  pairs live); Home's **Recently published** with Compare; a scene in the admin demonstration (`demo/scenes.ts`) and its
  screenshot; the docs. *As built (M24-C)*: all of it. Decided while building it: blocks are paired only between matched ones, at
  the same place, of one type and attributes, keeping a third of their words; lists, quotes and tables stay whole; the limits are
  cells of the comparison table after the common start and end (`DIFF_LIMITS`). The pictures share the compare route's tokens and
  use the compare route's slots, the tab's with `b`/`a` (after review; they were `pb`/`pa`). In a published compare the entries not selected are still outlined whole (their changed
  paths would take an `entries.diff` per part), and the open compare stays on `changesets.get`/`changesets.diff`, which its
  decision needs anyway. *After review*: the changeset page's Entries card and its changes are one list (a card per entry with its
  actions, conflicts, the Reviewed tick, pictures and field changes), and an entry without a page of its own is pictured on the
  page `changesets.compare`'s `shownOn` names (the first published page that references it, read for a page of entries at once).
- **After multi-site (#230) was merged in.** Each page is compared on its own site's preview address (`sites.list`'s `preview`,
  as the editor's pane): the compare route and the pictures take the template from the page's site, a site without one says so in
  place of the frames (and has no pictures), the changeset page offers Compare when it touches a site with one, and Home's Recently
  published follows the chosen site. `preview.createToken` with `versions` takes the changeset's lock before the token lock
  (ADR 0022) and records its creator as every token does (#235). The overlay migrations were renumbered after main's (Postgres
  0017, SQLite 0006); removing a site removes its overlays (their foreign key).

## End to end

- `E2E_ONLY=m24` in `scripts/e2e-admin.sh`: an open changeset compared and approved from the compare route; a seeded published
  changeset compared; flip mode at a phone's width; axe on each. Screenshots in `artifacts/admin-shots/m24/`.
- A compare check in `scripts/e2e-razor.sh`'s preview part: the Razor site's overlay names `compare`, outlines and scrolls.
