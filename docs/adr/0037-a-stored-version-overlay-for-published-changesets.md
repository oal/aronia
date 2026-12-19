# A stored version overlay, to compare a published changeset on its pages

M24 compares a changeset on its pages, before and after ([plan](../plans/m24-compare.md), [13](../spec/13-admin.md#comparing-on-the-pages-m24)).
An open changeset is easy: its after side is its preview stack, and its before side is what is published now. A **published**
changeset has neither: its drafts are gone, and what it replaced is no longer published. What is left are its versions. So a
preview token can read a **version overlay** ([GLOSSARY](../../GLOSSARY.md)): what is published now, except the changeset's
entries, read at the versions it published (after) or at the versions those replaced (before).

The M24 spike built that overlay per request, as the merged overlay of [ADR 0013](0013-projected-published-documents.md) is built,
and it was correct (15 of 15 snapshot reads on both providers) but slow: on Postgres with 20 000 pages, 6, 18 and 157 ms a page for
1, 50 and 500 overlaid entries, growing linearly, and caching the build saved little, because the cost is shipping the overlay into
every statement. Hence this decision.

## Decision

**A version overlay is stored, as derived data, and joined as a layer's rows are.**

- **Its key** is (changeset, side, site, schema hash): the documents are projected with one model for one site. A name-based UUID
  of the four (version 8, `VersionOverlayBuilder.LayerId`) is its **layer id**, so every host derives the same one, and a preview
  token names it in its details (`versions: { changeset, side, overlay, schemaHash }`).
- **Its tables** are in the system schema of both providers (Postgres migration 0017, SQLite 0006): `version_overlays` (the key,
  `built_at`, `last_used_at`; removed with its changeset), `overlay_documents` shaped as `draft_documents` are, with a tree page's
  `sort_key`, and `overlay_routes` (full paths; a null path covers its key). Their indexes lead with the layer id, as a layer's do.
- **Reads join it through those indexes.** The source is a `StackSource` with no layers and `Versions` set; the engine puts the
  stored overlay on it (`StackOverlay.Stored`) where ADR 0013's merged overlay goes, so every statement that already takes an
  overlay (`QuerySql.Relation`, `RouteSql.Effective` and `StackOwn`, the routes listing, search, references) reads the stored
  rows through a relation on their layer id instead of rows inlined in the statement. Both providers' published branch leaves the
  overlay's keys out (an anti-join through `overlay_documents_key`), since unlike a merged overlay's, its keys aren't drafted. The
  tree's walk takes its pages at the stored sort keys and counts every page the overlay has a row of as overridden. On SQLite the
  stack's temporary tables are filled from the stored rows by one `INSERT … SELECT` each, inside the database: nothing crosses into
  .NET, and the file is in the process. `Aronia:Query:OverlayLimit` doesn't apply.
- **Only `preview.createToken` builds it** (`versions: { changeset, side }`, for a published changeset only; anything else is
  `conflict`/`changesetNotPublished`), in the operation's transaction, after taking the changeset's lock shared (ADR 0022's order:
  before the token lock every token creation takes, and before the first write). The token it builds for is made as any preview
  token is (its creator recorded as `parent`, so revoking the creator revokes it), and the overlay is for the token's site. Its row is written first (`INSERT … ON CONFLICT DO UPDATE`), so a second build of the same overlay waits
  for the first and then replaces its rows; readers see one set or the other. **Reads never build one**, so a site-only host never
  writes.
- **Each side is replayed from the event log.** What of an entry was live just before the changeset published, and right after,
  is each part's version as its publication events (`entry.published`, `entry.unpublished`, `entry.deleted`, `entry.restored`;
  audit retention) leave it, in log order up to the changeset's own (`PublicationHistory`). A version's parents and its time say
  less: two publishes at the same instant tie, and neither records a part taken down before the changeset published it again,
  or an entry deleted before it restored it. Only for an entry the log has none of the changeset's events for (pruned, or brought
  by a sync without them) are the sides taken from the versions (the published version's published parent, else the newest as of
  just before). `changesets.compare` reads its parts' before and after the same way.
- **Every token builds it again**, rather than reusing one stored for its key. An overlay keeps the routes and places its pages had
  when it was built, and a build costs once per token (about once an hour per frame in the admin), never per read. So the overlay is
  as fresh as the newest token for it, with no rule for when something it depends on changed.
- **A token whose overlay was built for a schema hash no longer the one read by is refused** on its reads with
  `conflict`/`previewOutdated`; the admin makes a new token, which builds it again for the applied model.
- **Removal.** `previews.pruneOverlays` runs daily and removes an overlay built for a schema hash other than the applied one that no
  live preview token names, and any for which no token was made in `Aronia:Preview:OverlayRetention` (7 days, more than a token
  lives; a value below the 24 hours a token lives counts as 24 hours, or the guarantee below wouldn't hold). It locks the rows it
  removes first, skipping any a `preview.createToken` is building, and removes them in a statement of its own, so a token committed
  with a build is always seen (one DELETE would re-check a row it waited for against a snapshot from before the token). Removing a changeset removes its overlays (a foreign key). **The job isn't destructive** (`JobDefinition.Destructive` is
  false): it removes nothing a reader can still see — a live token is at most 24 hours old, so its overlay is never older than the
  retention, and one built for an older model is refused on its reads already — and whatever it removes, the next token builds
  again from versions, which it never touches.

## What it doesn't do

It overlays content, not addresses, and these are stated where the admin shows the comparison and in `changesets.compare`:

- every overlaid page answers at today's path on both sides (a page the changeset moved opens at today's address; one it took
  down at its last path in the route history; one it created has no route before it), and tree pages keep their published places
  (a page with no placement its drafted place);
- visibility is today's effective visibility on both sides, as of the build;
- both sides read as previews do, as a reader admitted to every group;
- vector search leaves overlaid entries out (full-text search has them, from the documents);
- if a replaced version isn't in the database (a sync, a restore), that part reads as published now.

It is exact for a recent publish of a changeset that moves or renames no page (while nothing else has published, after equals what is published and before equals a read taken
just before the publish: `VersionOverlayTests` and the property in `QueryProperties`), and drifts slowly as the rest of the site changes.

## Considered options

- **Built per request** (the spike): no new tables, no removal, and a cost per read that grows with the changeset.
- **Built per request and cached in the process**: the cost is the statements' size, not the build, so it saved a quarter.
- **Rows in `draft_documents` and `draft_routes` under the derived layer id**: no SQL would change, but every walker of draft
  documents (draft search, the find keys, invariants, discards and projections) would meet rows that aren't drafts.
- **Reuse a stored overlay until something changes**: needs a rule for "something" (publishes, moves above a page, visibility),
  where building per token needs none.
- **Stored, derived, joined as a layer, built per token** (chosen).

## Consequences

- A system-schema change in both providers: after it, older versions refuse the database (`NewerDatabase`).
- A published changeset's comparison costs a stack's read, as a preview of an open changeset does (the published branch's
  anti-join keeps listings off their sorted index): numbers in [docs/perf/m24-overlay.md](../perf/m24-overlay.md).
- The stored rows are derived: backups may carry them, environment sync doesn't, and dropping them loses nothing.
