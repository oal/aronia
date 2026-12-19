# M24: comparing a changeset on its pages

For those who build M24. What it is for the admin is in [13](../spec/13-admin.md#comparing-on-the-pages-m24), the protocol's side in
[07](../spec/07-frontend.md#comparing-two-frames-m24), the tokens and the new read in [06](../spec/06-api.md#comparing-a-changeset-m24), the
read source in [03](../spec/03-content-model.md#preview) and [05](../spec/05-storage.md#read-model-query-api), the phases in
[12](../spec/12-roadmap.md#comparing-a-changeset-on-its-pages-m24). Decided with the repository owner after a review of three clickable
prototypes (direction A of the three). Nothing of it is built yet.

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
  - It is content only. A page the changeset moved or renamed opens at today's address on both sides, with a note naming the old
    address. Routes are never overlaid.
  - A page the changeset created shows a placeholder on the before side; one it deleted or unpublished, on the after side.
  - If the replaced version is missing (a synced or restored database), that entry's before side shows it as published, with a
    note. `versions.prune` removes only checkpoints, so this is rare; nothing is designed around it.
- Out of scope: direct publishes without a changeset, abandoned changesets (no compare), comments on an entry or a field.
- **Reviewed ticks** are kept in the browser (`localStorage`, `aronia:reviewed:{user}:{changeset}`, per person and changeset), each
  keyed to the entry's fingerprint: the parts' revisions for an open changeset, the after versions' ids for a published one, so an
  edit clears that entry's tick and no other. They are a reviewer's own notes on their progress, not a decision: the host never
  stores them, and an approval stays the only stored decision. Signing out forgets them, as it does the recent entries
  (`model/recent.ts`).

## What the code has (from a reading of it)

1. **A published-only read is nearly free.** `StackSource([])` already reads as published everywhere: `ReadScope.Preview` is
   `Source is StackSource` (`src/Aronia.Core/Query/QueryEngine.cs:57`), an empty layer list is `ANY('{}')` on Postgres and an empty
   `stack_layers` on SQLite. `CreatePreviewTokenHandler` (`src/Aronia.Core/Operations/Tokens/TokenOperations.cs`) refuses an empty
   stack today (`usage`/`badInput`); it gains `published: true`, exclusive with `changesets` and `shared`.
2. **A version overlay stays a `StackSource`** (`src/Aronia.Core/Query/QueryPlan.cs`), with `Versions: VersionPin(changeset, side)`
   beside its layers, so every switch on `StackSource`, `RouteSql`, trees and references keeps working. `QueryEngine.PrepareAsync`
   calls a new `VersionOverlayBuilder` (beside `StackOverlayBuilder`, `src/Aronia.Core/Operations/Entries/`) instead of the layer merge:
   - after: `IContentStore.GetChangesetPublishedVersionsAsync`;
   - before: each after version's parent whose kind is `published` (`ParentVersionIds` also holds the layer's last checkpoint,
     `Publisher.cs` where the version is written); none means the changeset created the part;
   - parts the changeset unpublished or deleted: from the `changeset.published` event's payload, with
     `GetVersionAsOfAsync(entry, locale, publishedAt - 1 tick)` for the version they had.

   It builds `LoadedEntry`s with the chosen version as published and no draft, runs `DraftProjection.BuildAsync`, pins `sys.url`
   to today's route (the projection derives `sys.url` from the version's slug) and emits no routes. Its result is cached per
   (changeset, side, site, schema hash): versions never change, and a seed can hold hundreds of entries, which the per-request
   `Aronia:Query:OverlayLimit` (200) would cut.
3. **Both providers' stack SQL assumes the overlay's entries are drafted in a layer.** The published branch of Postgres'
   `QuerySql.Relation` leaves out only rows a layer has (`NOT EXISTS` against `draft_documents`), and SQLite's
   `PreviewStack.Untouched` (`src/Aronia.Sqlite/PreviewStack.cs`, used by `QuerySql`, `SearchSql` and `TreeWalk`) does the same. A
   version overlay with no layers would return each overlaid entry twice. Both gain the overlay's anti-join, as does
   `RouteSql.Effective`'s route branches (a no-op for an overlay without routes, kept for safety).
4. **No read describes a published changeset.** `changesets.diff` returns nothing once a changeset is published (its drafts are gone;
   `total` is 0), and `changesets.get` builds from drafts. A new read, `changesets.compare` (`GET /changesets/{changeset}/compare`,
   paged like the diff, `usage`/`badCursor` likewise; an abandoned changeset is refused), gives per entry its kind (`changed`,
   `created`, `deleted`, `unpublished`, `moved`), its parts with the before, after and current version ids, `changedAgain` (`by`,
   `at`), `beforeMissing`, and its own page (today's path, and the old path when it was renamed). For an open changeset it answers
   from the drafts as `changesets.get` does, so the admin reads one shape. The published drawer uses `entries.diff` from the before
   version to the after one, which exists.
5. **Tokens.** `preview.createToken` gains `published` and `versions: { changeset, side: before|after }` (only for a published
   changeset; anything else is a new `conflict`/`changesetNotPublished` in `ReasonCatalog`, beside `changesetNotOpen`).
   `GET /api/query/v1/preview` (`src/Aronia.AspNetCore/QueryEndpoints.cs`) answers the same fields, and `PreviewSession`
   (`packages/preview/src/server.ts`) gains them as optional; older adapters ignore them.
6. **Two frames in one tab need two slots**: the tab's slot plus `-a` and `-b`. With one slot their cookies would overwrite each
   other (`packages/preview/src/slot.ts`). `usePreviewToken` (`packages/admin/src/editor/preview/frame.ts`) keys its token by kind
   too.
7. **The protocol gains one additive feature, `compare`**, named in `aronia:ready`'s `features` (`PREVIEW_FEATURES` in
   `packages/preview/src/bridge.ts`), as M23's `open` was:
   - admin to page: `{ type: "aronia:outline", version, entries: [{ entry, paths? }], style: "solid" | "dashed", labels }`, applied
     again after each render;
   - page to admin: `{ type: "aronia:scroll", version, anchor: { entry, path, offset } | null, ratio }`, at most once per animation
     frame, only after the person scrolled;
   - admin to page: `{ type: "aronia:scrollTo", version, anchor, ratio }`: scroll to the anchor's region, else to the ratio, and send
     no `aronia:scroll` back for it.

   A frame whose overlay doesn't name `compare` gets `aronia:highlight` of the selected entry instead, and the bar says its scrolling
   isn't synced. `bridge.ts`, the admin's `editor/preview/link.ts` and 07 change together; Razor (`packages/razor`) has it by being
   built again, and the React and Astro adapters re-export it.

## Spikes, before the phases they serve

1. **The overlay's anti-join** on both providers, and its cost on a listing of a large site (the `LatencyBenchmark` shapes).
2. **A page's documents from stored versions**, with `sys.url` pinned to today's route: the projection, references to an overlaid
   entry, a tree page that moved since.
3. **Two preview slots side by side in Chromium**: the partitioned cookies (CHIPS) of two frames of one site in one tab, across sites
   too.
4. **Live mini-frames as pictures** on the changeset page: memory and time for a page of entries, at most a few live at once.

Spike 2's outcome is ADR 0037 (the version overlay as a read source), written with M24-B.

## Phases

Each ends with a verifier whose findings go into the next.

- **M24-A, comparing an open changeset.** Published-only preview tokens; the `compare` feature in the overlay and the admin; the
  compare route for open changesets with two frames, flip mode and the width switch; the rail (the entry's own page and where it is
  used); the reviewed ticks in the browser; the drawer as the changeset page has it; Approve and Reject from the top bar; **Compare
  on pages** on the changeset page and in each entry's diff; stories, en and nb, axe.
- **M24-B, comparing a published changeset.** The version overlay in the core on both providers (ADR 0037); its property test: before
  equals a read taken before the publish, and after equals the published read while nothing else has published; `changesets.compare`
  (its tests, the OpenAPI document and the typed client regenerated); the published compare with its
  notes (changed again since, moved, before missing) and placeholders (created, deleted, unpublished).
- **M24-C, ways in and better diffs.** Rich text diffed inline (by word, within paired blocks); images as thumbnails in diffs; small
  before and after pictures per entry on the changeset page (lazy, at most a few live at once, if spike 4 allows; else a **Show
  page** button); Home's **Recently published** with Compare; a scene in the admin demonstration (`demo/scenes.ts`) and its
  screenshot; the docs.

## End to end

- `E2E_ONLY=m24` in `scripts/e2e-admin.sh`: an open changeset compared and approved from the compare route; a seeded published
  changeset compared; flip mode at a phone's width; axe on each. Screenshots in `artifacts/admin-shots/m24/`.
- A compare check in `scripts/e2e-razor.sh`'s preview part: the Razor site's overlay names `compare`, outlines and scrolls.
