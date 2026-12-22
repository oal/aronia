# The Query API reads a denormalised read model projected at publish time

Publishing writes, in the same transaction, one published document per entry and locale where it is live: the
invariant part and the variant merged, computed fields included, references kept as ids. It also writes the routes.
The Query API then resolves a page with one route lookup plus one primary-key read, and expands references in one
batched query per depth. Referenced data is resolved at read time instead of being copied into documents, which
avoids fan-out reprojection when a widely referenced entry changes.

## Shared entries

Site-scoped entries get one document per (site, entry, locale). **Shared entries** (usable from every site) are
never pages, so the site changes nothing that is stored in their document. They are projected **once per locale**,
with `site_id` null. The site context is applied when they are read: the site's fallback chain and the type's
`[AllowedIn<…>]` sites. This avoids storing a copy per site × locale.

## Preview reads the same shape, in layers

Previews use **materialised draft documents**, not overlays computed per request:

- A **layer** is the shared drafts, or one changeset. Every draft write projects that entry's draft document for its
  layer, in the same transaction, into `draft_documents`. Draft routes go into `draft_routes`. An unpublish or
  delete inside a changeset writes a tombstone row.
- When a publish changes an entry, the same transaction reprojects that entry's draft documents in every layer that
  has one, because a draft reads as its changed fields over the current published version.
- A **stack** (what a preview token names) is read as the published documents plus the stack's layers, picking the
  highest-priority layer per (site, entry, locale) with `DISTINCT ON … ORDER BY` layer priority.

Listings, `where`, `sort`, keyset paging and draft-only routes then go through the same query engine code as
published reads. Overlays computed per request for *every* drafted entry (the v1 plan in an earlier version of this
spec) would have needed a separate code path for filtering and sorting a union of overlaid and published rows.

### Amendment (M5-A): a per-request overlay for the overlap

Taking the highest layer's whole document per entry is wrong where layers overlap: publishing the layers in order keeps
a lower layer's changes to the fields a higher layer doesn't change (a shared draft's heading and an agent's changeset
summary on the same entry, the common case), and a page drafted in one layer under a parent another layer renames
gets its path from the published parent. Spec 11 promises preview equivalence, so the stack now reads the overlap
merged:

- One indexed query over the stack's drafts, recorded changes, `draft_documents` and `draft_routes` names the overlap in
  the request's site: entries that more than one of the stack's layers changes (by drafts and changes, not by documents: a
  layer that drafts only the invariant part of a never-published entry has no document of it), pages drafted in one
  layer whose tree parent has a canonical draft route in another, pages drafted in one layer that another derives a route
  for (one moves the page, the other renames a page above its published place), mounted pages with a route in one layer under a
  mount another layer moves (M5-A2), and drafted settings that say where a mount is (#301), which come first so the limit below
  never leaves them out.
- For those entries only, the domain core (`StackOverlayBuilder`) merges the layers' drafts field by field, bottom
  layer first, and projects the result with the projection every layer uses (computed values, `sys.title`, reference
  ids, the route with each tree page's parent path read from the stack, the overlay's own when the parent is in it);
  structural changes apply as publishing the layers in order applies them (M5-A2): a delete in a lower layer holds
  unless a higher layer restores the entry (publishing a higher layer's drafts of a deleted entry is refused), and an
  unpublish holds in a locale unless a higher layer restores the entry or the higher layers draft every part it needs
  to be live there: the invariant part and the locale's variant after a whole-entry unpublish, the variant after a
  variant's (publishing a part's draft republishes only that part; M5-B corrected M5-A2, which let any draft above
  undo the unpublish). A held unpublish that some locales escape becomes one tombstone per locale it still takes down.
  The page comes back after its siblings in the tree. Pages below an overlay page whose path changed, or that has one only in
  the merged stack, get theirs from the stack's own tree, level by level: their parent's path in the stack and their own
  slug (#283; until then their layers' routes were rewritten by path prefix, which left out pages no layer alone gives an
  address). That is at most three statements per level that changes, however many pages it has.
- The merged documents and routes travel into the statement as a relation (`jsonb_to_recordset` over base64 JSON, so
  it fits any statement whatever its parameters) that takes priority over the layers' rows in `QuerySql.Relation` and
  `RouteSql.Effective`. Listings, filters, sorting and paging stay in SQL; nothing is stored, so there is nothing to
  invalidate. A batch builds it once per site.

The materialised layers stay the basis: the overlay is empty (one query) for a single-layer stack or layers that don't
overlap, and small otherwise. A mount's path is that of the page the merged settings point to, in the stack; mounted pages
whose layers (or the published site) have the mount elsewhere are routed below it (#301; until then the highest layer's own
mount was taken, which is wrong when one layer points the settings at another page and a higher one renames the old). That is a
fixed number of statements plus four per mount whose path differs, however many pages are below it. Reference prefixes take
their anchor from the entry's highest layer.

**Cost and its cap (M5-A2).** The overlay's entries are loaded set-based (`IContentStore.GetEntryInputsAsync`: seven
statements whatever the overlap), merged and projected in memory, on the Query API's connection pool, so its
`statement_timeout` applies (a timeout is `unavailable`/`queryTimeout`). Above `Aronia:Query:OverlayLimit` overlapping
entries (default 200) the rest read as their highest layer has them, and the response says so: an `overlayLimited`
warning in `meta.warnings` and `Aronia-Overlay: limited; left-out=N`. A preview of a very large stack degrades instead
of getting slower with every entry; docs/perf/m4.md has the measurements. Caching the overlay per stack and layer
revisions was considered and left out: at about 0.2 ms per merged entry it isn't needed yet, and it would need a
revision per layer that every write bumps.

## Consequences

- Published and draft documents are derived data. They are rebuilt in the background after schema changes, and
  each records its schema hash. Until a document is rebuilt, reads upgrade it with the manifest history
  ([ADR 0021](0021-schema-expand-contract.md)).
- Every draft write reprojects one entry, and changing an invariant draft reprojects that layer's documents for each
  of the entry's locales. Both are bounded and cheap.
- A tree page's draft slug change recomputes that layer's draft routes for its subtree.
- The layer mechanism is also the likely basis for content variations later
  ([12 Roadmap](../spec/12-roadmap.md#deferred-dont-block-anything-yet)).
