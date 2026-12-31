# 05 Storage

This page describes the storage on Postgres, the reference. `Aronia.Sqlite` keeps the same contract (`IStorage`) and the same model in a SQLite
file, for small sites in one process: its tables mirror these, with JSON and times as text. How to run it is in
[02](02-architecture.md#sqlite-storage), why it exists in [ADR 0036](../adr/0036-sqlite-as-a-second-storage-provider.md).

PostgreSQL 18+ is the only stateful dependency besides a blob store. Aronia's tables live in their own
schema (`aronia`, configurable), so a host app can keep its own tables beside them. Data access is Npgsql with
explicit SQL ([ADR 0009](../adr/0009-explicit-sql-no-orm.md)).

## Design rules

1. **Write model and read model are separate.** Versions are the write model, and they are immutable. Published
   documents and routes are the read model: derived, rebuildable, and shaped for one-lookup reads
   ([ADR 0013](../adr/0013-projected-published-documents.md)).
2. **JSONB for field values, real columns for everything the system queries.** Field values live in JSONB.
   Identity, placement, status, locale, pointers and timestamps are typed columns with foreign keys.
   `[Filterable]` and `[Sortable]` fields get expression indexes on the read model. A JSON value Aronia stores
   nests at most 1000 levels deep, the writer's maximum, and stored JSON is read to that depth (`StoredJson`), so
   documents, drafts, versions, events and their wrappers read back as written.
3. **Integrity in the database where it is cheap:** foreign keys, unique constraints and check constraints. Rules
   that need the schema or the policy are enforced in the domain core. No business logic in triggers (triggers that silently
   overwrite values and race are a known trap).
4. **Ids are UUIDv7** (`uuidv7()`), so they are time-ordered, index-friendly and globally unique across
   environments.
5. **Every write commits its events in the same transaction** ([ADR 0010](../adr/0010-event-log-outbox.md)).

## Tables (sketch)

Names and columns are a starting point, not a final DDL.

### Model and sites

| Table | Key columns | Notes |
|---|---|---|
| `schema_revisions` | `id`, `hash`, `manifest jsonb`, `applied_at`, `applied_by`, `plan jsonb`, `history jsonb` | History of applied manifests, used by read-time upgrades; `plan` is the applied plan with its steps' classification, actions and analysis; `history` the cumulative key history as of the revision (earlier and pruned keys, keys that changed hands) |
| `content_migrations` | `id`, `changeset_id`, `applied_at`, `applied_by` | Content migrations that have run, with the migration changeset each wrote (a published one doesn't run again) |
| `sites` | `id text`, `config_hash` | A mirror of the code-declared sites, for foreign keys and joins |
| `locales` | `code`, `fts_config regconfig` | Per-locale text-search configuration. As built (M4-B), applying the schema adds the sites' locales with their language's configuration (`english` for `en`, `norwegian` for `nb`, `simple` when Postgres has none); an operator may change it, and it is kept |

### Content (write model)

| Table | Key columns | Notes |
|---|---|---|
| `entries` | `id uuid`, `type text`, `site_id null`, `lifecycle` (`active`, `deleted`), `created_at`, `created_by_actor`, `revision bigint`, `created_in null`, `singleton_key null` | Identity, and the entry's revision sequence: every write to any of its parts (publishes included) takes the next number, so a read combining the invariant part and a variant has one revision. Writers of an entry are serialised by the entry lock (below). `created_in` names the changeset an entry was created in while it exists only there. `singleton_key` is a singleton's key in its site (empty, or a keyed singleton's value), unique per type and site. |
| `parts` | `(entry_id, locale)` with `locale = ''` for the invariant part; `published_version_id`, `published_at`, `first_published_at`, `revision`, `field_revisions jsonb`, `published_revision`, `published_field_revisions jsonb`, `publish_until timestamptz null`, `publish_until_failure jsonb null`, `publish_until_retry_at timestamptz null`, `publish_until_attempts integer`, `created_revision bigint` | One row per invariant part or variant. `revision` is the revision of the part's authoring view and `field_revisions` the revision at which each field's view last changed. They live on the part, not the draft, so a stale patch is checked against changes made before a publish or a discarded draft; a publish that changes the base under the shared draft (a changeset's) bumps the fields whose view changes. `published_revision` and `published_field_revisions` do the same for the published view, which is what a changeset reads for a part it hasn't forked. `publish_until` is the part's end time ([03](03-content-model.md#publish-until)); `publish_until_failure` and `publish_until_retry_at` keep a refused attempt and its wait; `publish_until_attempts` counts them. `created_revision` is the revision that created the part (0 for parts from before the column). Versions hold no end time. |
| `versions` | `id uuid`, `entry_id`, `locale`, `number`, `kind` (`published`, `checkpoint`), `data jsonb`, `parent_id` (placement), `schema_hash`, `parent_version_ids uuid[]`, `changeset_id null`, `actor`, `created_at`, `reason null` (`save`, `autosave`, `review`; set exactly for checkpoints), `note null`, `draft_revision null` (a checkpoint: its draft's `revision`), `beside jsonb null` (what the entry's other parts were: for a checkpoint as its draft's `beside`, for a published version what was published) | Immutable. Inserted only. Full snapshots. A checkpoint's `changeset_id` is its draft's layer (null for the shared draft); a published version's is the changeset that published it. `number` is one sequence per part across both kinds. Indexed by `(entry_id, created_at DESC, number DESC, id DESC)` for history, checkpoints by layer and by age, and published versions by changeset (a partial index, so deciding a changeset's sites doesn't read its checkpoints). |
| `drafts` | `(entry_id, locale, changeset_id)` with `changeset_id` null for the **shared draft** (`UNIQUE NULLS NOT DISTINCT`); `revision bigint`, `data jsonb` (full snapshot), `parent_id` (the drafted tree parent; a tree page's place is its drafted place, below), `changed_fields text[]`, `bases jsonb` (field → the published version it was based on), `conflicts jsonb`, `field_revisions jsonb null`, `beside jsonb null` (each other part's draft revision in the layer or its last published version, when this draft was written; null when not known), `carried_only boolean` (a draft only a matched-list carry wrote), `updated_by_actor`, `updated_at` | Mutable. `changed_fields` is recomputed against the base on every write. In v1 it lists top-level fields. `conflicts` holds the conflict markers (`field`, `base`, `published`, `theirs`, `mine`, `at`). `field_revisions` is a changeset draft's view revisions (null for the shared draft, whose live on the part). Checkpoints are copied to `versions` (an explicit save, the autosave history; [03](03-content-model.md#history)). |
| `draft_places` | `entry_id` (cascades with the entry), `parent_id null`, `sort_key text COLLATE "C" null` | *M14-A4*: a tree page's **drafted place** in the shared draft, while it has no placement (never published, unpublished in every locale, or deleted): the parent the shared draft's tree shows it under and its sort key among its siblings there ([03](03-content-model.md#entries)). One row per such page outside changesets, apart from its drafts, so nothing that throws a draft away (an edit undone, `drafts.discard`, a rebase) loses the place ([#drafted-places](#drafted-places)). A changeset's places are its `create` and `move` changes. |
| `draft_leases` | `(entry_id, locale, changeset_id, field)` with `changeset_id` null for the shared draft (`UNIQUE NULLS NOT DISTINCT`), `actor`, `agent`, `session`, `taken_over_from null` (the holders), `acquired_at`, `renewed_at`, `expires_at` | Edit leases, on one top-level `field` or the whole part (`''`), per layer; advisory unless `Aronia:Leases:Blocking` ([13](13-admin.md#edit-leases)). `locale` is `''` for the invariant part. The holder is the actor and, for an agent, its client. Both foreign keys cascade. A row is live while unexpired and its changeset, if any, is open, in review or approved; reads ignore the rest and `retention.expired` removes expired rows |
| `presence` | `(entry_id, locale, changeset_id, holder)`, `actor`, `agent`, `since`, `expires_at` | Who is where, until when ([13](13-admin.md#presence)). It writes no events, and has no foreign keys, so a report never waits for a write |
| `placements` | `entry_id`, `parent_id`, `sort_key text`, `folder_id`, `tree_path text` | The **published** placement, for subtree queries. `tree_path` is the materialised path of ids from the site's root page (`{root}/{…}/{id}`), prefix-indexed; a move rewrites its subtree's paths. (Plain text rather than `ltree`, so Aronia needs no extension.) Siblings never share a `sort_key` (`placements_sibling_key`, unique on site, parent and key with nulls not distinct, checked at commit; the constraint's introduction gave the ties publishing had left distinct keys in their order): publishing moves a recorded key a sibling took since right after it ([03](03-content-model.md#entries)). |
| `reference_index` | `from_entry_id`, `from_locale`, `from_version_id null`, `from_changeset_id null`, `draft`, `published`, `latest`, `field_path`, `to_entry_id`, `kind` (`ref`, `asset`, `link`, `richTextLink`, `component`), `required` | The reference index (named so because `references` is reserved in SQL). Rows for every version, and for each draft's changed fields (its unchanged fields are the published version's). `published` marks the rows of each part's current published version, with a partial index; `latest` marks those of its last published version, which is the same version while published and the one before it was unpublished, with a partial index for outgoing pages. Paths address components by key (`sections[k:7Hq2].background`). `required` is as the model had it when the row was written; a rule works it out from the current model as it reads the rows (`RequiredReferences`), so a model change rewrites none: by the path and the referring entry's type, and only where a required field can be at the path but the path doesn't settle it (it goes through a component, whose type it doesn't say, or a new field has taken a renamed one's earlier key), by the versions that hold them, each read once for everything a publish takes down or narrows, 25 at a time. Only an unpublish, a delete, a narrowed visibility and `entries.whereUsed` ask. |
| `changesets` | `id`, `title`, `description`, `kind` (`named`, `agent`, `migration`, `sync` since M10-B), `owner` (actor), `owner_key`, `state`, `publish_at`, `scheduled_by` (the whole actor, scopes included), `content_hash`, `failure jsonb`, `attempts`, `retry_at` (the worker's failed attempts and backoff), `version` (row version for concurrency), `closed_sites` (a text array on Postgres, JSON on SQLite; null while open, the sites of its entries at end with `""` for shared), `created_at`, `updated_at`, `published_at` | `owner_key` (actor and client) identifies an agent's per-client changeset; a partial unique index allows one open per key, and another counts a key's agent changesets, whose ids are UUIDv5 of the key and that count. `content_hash` is stored when the changeset is scheduled or published. `failure` is the problem of a scheduled publish that failed. A partial index on `(publish_at, id) WHERE state = 'scheduled'` serves the worker. `closed_sites` keeps a finished changeset's visibility after its drafts and changes go. |
| `changes` | `changeset_id`, `entry_id`, `locale null`, `kind` (`create`, `move`, `unpublish`, `delete`, `restore`, `visibility`, `publishUntil`), `payload jsonb`, `created_at`, `created_by` | Structural changes, unique per (changeset, entry, kind, locale). A changeset's drafts live in `drafts`. A published changeset keeps its changes as its record; its drafts are consumed. A `publishUntil` change carries the time or null in its payload, for the whole entry (null locale) or one language. |
| `changeset_reviews` | `id`, `seq` (identity: the order steps happened in), `changeset_id`, `kind` (`requested`, `approved`, `rejected`, `dropped`), `content_hash`, `actor` (the whole actor), `method` (an approval's step-up: `passkey`, `oidc:{provider}`, `local`), `comment`, `at`, `seen` (a decision's: each entry with a hash of its state around the drafts and the checkpoint of each drafted part; null when what was read isn't known) | A changeset's review history. An approval is valid only while `content_hash` is the changeset's, after the last `rejected` or `dropped`, and while its approver can still approve |
| `changeset_authors` | `(changeset_id, actor_kind, actor_id)`, `agent`, `first_at`, `clients` | Who wrote to a changeset (four-eyes): recorded when a write ends; an agent's writes count for its user; `agent` once any came through an agent; `clients` (M22-B) the clients the writes came through, for `changesets.list`'s `authorClient` (empty for writes recorded before) |
| `schema_approvals` | `plan_hash`, `from_hash`, `to_hash`, `approver` (the whole actor), `method`, `approved_at` | Approved schema plans: outside development destructive steps apply only as one |

### Read model (Query API)

| Table | Key columns | Notes |
|---|---|---|
| `published_documents` | `(site_id null, entry_id, locale)`, `type`, `visibility`, `doc jsonb`, `sort_keys jsonb` (nullable; [Sort keys](#sort-keys-497)), `head jsonb` (generated from `doc`: [Document heads](#document-heads)), `ref_ids uuid[]`, `cache_tags text[]`, `schema_hash`, `published_at`, `etag` (derived from `doc` by SQL, so every rewrite of a document changes it), `parent_id` and `sort_key` (a tree page's placement, null for other entries) | The invariant part and the variant merged, computed fields included, references kept as ids. One row per site and locale where a site-scoped entry is live. **Shared entries have one row per locale, with `site_id` null**, and the site context (fallback chain, `[AllowedIn<…>]`) is applied when read. `published_at` is the document's `sys.publishedAt` (what `publishedAt` sorts and filters on), not when the row was written: a document projected again without its parts publishing (another locale's publish, a schema action) keeps its place in listings. `parent_id` and `sort_key` repeat the page's `placements` row on each of its live documents, so the tree index holds only pages live in a locale (06, [trees](06-api.md#trees)); every writer keeps them in step. The property suite checks it (`Invariants.TreeColumnsSql`, every site and locale) after every step of the route programs (moves, renames, unpublishes, republishes, deletes and restores), and after each case of the stack properties (`TreeProperties`, and `QueryProperties`, whose cases also publish a second locale's variant). |
| `routes` | `(site_id, locale, path)`, `entry_id`, `kind` (`canonical`, `mount`, `anchor`, `redirect`, `prefixRedirect`, `fallback`), `anchor_route_id null`, `anchor_key null`, `anchor_entry_id null`, `status`, `location null`, `source_entry_id null`, `expires_at` | Unique on canonical routes. Tree pages store full paths. **Anchored routes store a path relative to their anchor** (`anchor_route_id` + `2027/hello`). An anchor is a `mount` row (keyed by `anchor_key`, the singleton field that chooses the mount page, with the page as `entry_id`) or an `anchor` row: a non-resolving prefix taken from a referenced entry (`anchor_key` and `anchor_entry_id`, such as a category). Moving an anchor changes one row and adds one prefix redirect (whose `anchor_route_id` is the anchor). A `redirect` row sends its path to `entry_id`'s current URL (or to `location`); a manual one with status 410 and no `location` answers gone for good. History redirects expire, manual ones carry their `Redirect` entry in `source_entry_id`. Canonical uniqueness is a deferred exclusion constraint, checked at commit, so a publish can swap subtrees row by row. |
| `draft_documents` | `(layer_id, site_id null, entry_id, locale)`, `tombstone bool`, plus the columns of `published_documents` (`published_at` null for a part never published, `sort_keys` null for a tombstone) | The same shape as published documents, for one **layer**: `layer_id` is the changeset id, or the nil UUID for the shared drafts. Written with every draft write, and reprojected when a publish changes the entry. A tombstone marks an unpublish or delete inside a changeset. |
| `draft_routes` | `(layer_id, site_id, locale, path)`, `entry_id`, `kind`, `anchor_key`, `anchor_entry_id`, `derived_from` | Draft routes per layer, so preview resolves draft-only paths and draft slug changes: each drafted page's full path in the layer, routes a drafted tree page derives for its descendants (`derived_from`), and the layer's own `mount` rows. Not unique: drafts may collide until a publish validates them. |
| `search_documents` | `(site_id null, entry_id, locale)`, `type`, `visibility`, `tsv tsvector`, `indexed_at`; `embedding vector null` from v1 | Indexed asynchronously from events (the search indexer, 10): one row per published document, the vector of its title (weight A) and `[Searchable]` fields. As built (M4-B) without `embedding` (pgvector is v1). `snippet_text`, `snippet_outline`, `snippet_tags` and `snippet_words` (Postgres), `snippet_etag` and `snippet_fields` are the text search snippets are excerpted from ([10](10-platform.md#search)). `title` has the words of the title alone, with an index of its own, for `entries.search`. `title_words` (Postgres) has the title's words as written in the simple configuration, in both `search_documents` and `draft_search_documents`, for a query of only stop words. `referenced_titles` is the hash of the resolved titles of the document's searchable references (empty when none, null until built), in both `search_documents` and `draft_search_documents` |

Query API reads are designed to need:

- **resolve:** one index lookup in `routes` (for an anchored route, a longest-prefix match on the anchor, then the
  rest of the path), then one primary-key lookup in `published_documents`, often a single join;
- **references:** one `WHERE (site_id, entry_id, locale) = ANY(...)` batch per expansion depth. Depth 1 also
  supplies every reference stub's title and URL;
- **listings:** one query on `published_documents`, with expression indexes on filterable fields and keyset
  pagination.

As built (M4-A), a listing reads the documents of the site and the shared ones with the type and field keys inlined
(manifest identifiers), so the partial expression indexes and `published_documents_listing` apply. **A listing is sorted and cut before its
documents are written out:** the statement orders and limits the rows, and only then turns the page's documents into the
answer (whole, or cut to a selection's fields). Both providers do this. On SQLite
the page's rows go through a second sort with their documents, which only shows with very large ones.

A listing has **two shapes**, chosen in one place (`DocumentQuery.RangeTypes`):

- **Merged from index ranges:** published documents of the **types the request names**, sorted first by `publishedAt`, `title` or a
  content field (which an index gives in order). A range is one type (named twice, or by a former key too, it counts once), one locale of
  the fallback chain and one scope (the site's documents, the shared ones), read in the page's order and cut at its length; a cursor splits it
  into the rows tied with the last one on the first sort key, those after its value and those without one, so each part is a seek. On Postgres the
  shared range's order starts with its (null) `site_id`: without it Postgres doesn't see the index's order, and reads and sorts the range whole. A later
  locale's range only gives entries with no document in an earlier locale (a key probe per row), and the filter and the reader judge the
  variant chosen, so a hidden or filtered variant never falls back to a later one. A later locale is read only up to the sort key of the row
  that filled the page from the earlier ones. Postgres merges the ranges in one statement, without JIT (its estimates are far above what the
  ranges read); SQLite runs a kept statement for each and orders the rows they give, since one statement over all of them would be too long
  to keep prepared.

  There are **at most 8 ranges** (`MaxRanges`), and **at most 64 ranges × filter terms** (`MaxRangeTerms`; a term is a value of a comparison
  or an `and`, `or` or `not`, and an `ancestor` counts 8), since every range has its own copy of the filter. One type in a locale with one
  fallback is 4 ranges (2 for pages and singletons), so it takes a filter of 16 terms; two shared types with one fallback, or four page types, are 8.
- **One statement over every match** for the rest: a listing that names no type (it covers types this host doesn't know yet, and planning
  one range for each of a model's types cost a small site more than it saved), preview stacks, `updatedAt`, `createdAt` and
  `firstPublishedAt` (no index), a field stored under different keys by type (an older host), named entries (webhook dispatch), more ranges or
  terms than the bounds, and one locale with a filter over types that can be shared (reading each scope in order there cost far more on
  Postgres than filtering the whole type). With a fallback chain it reads `DISTINCT ON (entry_id)` over the chain's locales first (SQLite a
  window over them), then filters and sorts, and reads every match. Keyset predicates expand to `(k1 after v1) OR (k1 = v1 AND k2 after v2)
  … OR (… AND id > last)` with Postgres's null placement. Counts always read every match. On Postgres a listing whose filter has an
  `ancestor` term, its count and its preview-stack form run without JIT (`set_config('jit', 'off', true)` in the same batch, local to the
  batch's transaction), since from two ancestor terms the estimate can jump past `jit_above_cost`. `entries/counts` runs without JIT always.

**What a merged page costs** is its ranges times the page, when the site is read in its own order. The worst case is a
range that gives few rows of what it holds: a later locale whose entries have a variant earlier in the chain that the
reader doesn't see or the filter doesn't match, or one translated whole but published long after the translation. It is
read once to its end, with one key probe for each row the filter and reader keep: never more than the listing's matches
once, and no repeated rounds. A small site pays for a merged page in planning.

**An offset** reads up to the offset before the page. A single statement puts `OFFSET` beside `LIMIT` in the inner
select that sorts and cuts, so documents are still written out only after the cut. A merged page cuts each range, and
each locale's CTE, at `offset + limit + 1` rows; the key that bounds a later locale is the row at `offset + limit`; and
only the outer union, or a lone range, skips the offset. On SQLite, with an offset, a listing of one type, one locale and
the site's own documents reads one statement instead of merged ranges: each range would read up to the offset, while one
statement skips once. Postgres keeps the merged shape. An offset's cost grows with the offset, not with the site.

The engine names its source (`ReadSource`), and storage turns it into the relation the SQL reads, which is where a stack's `DISTINCT ON … UNION ALL` (below) goes.

**Preview reads** run the same queries over the published rows plus the stack's layers, taking the highest-priority
row per entry (the sketch; the built form follows):

```sql
SELECT DISTINCT ON (site_id, entry_id, locale) …
FROM (SELECT …, 0 AS priority FROM published_documents …
      UNION ALL
      SELECT …, l.priority FROM draft_documents d JOIN unnest($layers) WITH ORDINALITY AS l(id, priority) ON d.layer_id = l.id …) AS rows
ORDER BY site_id, entry_id, locale, priority DESC
```

Tombstones win like any other row and are then filtered out. Filtering, sorting and keyset paging apply to the
result, so a draft that changes a sorted or filtered field moves or appears correctly.

As built (#199), storage cuts the returned document to a selection that names fields (rather than `*` or no
selection): `DocumentFieldCut` holds, per entry type, the stored field keys the selection reads — each selected field's
`ReadKeys` (its key, aliases and earlier or newer keys) and the type's computed values, leaving out fields whose
visibility doesn't admit the reader — and is built once per selection, schema, types and reader. The SQL replaces
`doc.fields` with a JSON object of only those keys (Postgres and SQLite each have their `DocumentCutSql`; the key and
type arrays are bind parameters, never spliced field names), keeps every other top-level key (`id`, `type`, `locale`,
`sys`) whole, and cuts `fields` to `{}` for a type the selection doesn't know. Listings (`QuerySql.Compile`), preview
stacks, overlays, trees, search hits, singleton and entry reads and field-fallback lender documents all use it;
`where`, `sort`, keyset paging and counts by a field still read the whole stored document; what isn't a field comes from its [head](#document-heads). A search snippet is
excerpted from the text kept with the search document ([10](10-platform.md#search)), so it reads no document. Where none is kept, Postgres
excerpts from the whole stored document in SQL and, when the cut leaves out a rich-text searchable field, sends a document cut to the
searchable fields for the snippet's section; SQLite reads the document for both. Neither is ever returned in the hit's `fields`. Reference
stubs are already cut to what they show (`ReferencedRow.Whole`); whole documents of expanded references are still read
whole. A `*` or absent selection returns documents unchanged.

As built (M4-B), `QuerySql.Relation(StackSource)` reads the published documents no layer of the stack has a row for
(`NOT EXISTS` against `draft_documents`), `UNION ALL` the layers' rows, `DISTINCT ON (site_id, entry_id, locale, type)`
by layer priority with tombstones dropped after it. The anti-join keeps the published branch on its indexes and sort
order (a listing on a 100 000-page site doesn't sort the whole site), and conditions on the site, the locale and the
type reach both branches (the type is in the `DISTINCT ON`; it never changes for an entry). Layer ids are inlined as a
UUID array literal, so the same relation sits in every statement (listings, reference lookups, trees, singletons,
routes, search). Canonical routes go through `RouteSql.Effective` the same way: published routes no layer touches,
plus per (site, locale, entry) the highest layer's draft route, where a layer that has a document of the entry but no
route for it (a tombstone, a page without a path there) hides the published route. A stack's tree reads its
layers' rows once per page (each page with a document in the locale: its drafted parent from `sys.parent`, the sort
key a publish would give it from the moves and creates in its changesets), and the walk merges them with the
published tree index without the pages the layers have rows of; breadcrumbs walk the same parents. Its routes
listing merges the same way: published routes no layer touches, and the layers' own, each read in (locale, entry)
order and limited on its own.

As built (M5-A), where a stack's layers overlap the engine first builds an **overlay** per request (ADR 0013,
amended): `FindStackOverlapAsync` names the entries that more than one layer changes (by their drafts and recorded changes,
since a layer may change an entry it has no document of: the invariant part of one whose variants are drafted only in
another layer), the pages drafted in one layer whose parent has a canonical draft route in another, and the pages drafted in one
layer that another derives a route for (it moves a page above their published place), and the drafted settings that say where a
mount is; the domain core merges and projects those
entries, reads everything above them in the stack in one statement (`GetStackAncestorsAsync`), and gives the pages below one
whose path changed theirs level by level, following the stack's own tree (`GetStackChildrenAsync`: two statements a level, three
where a layer drafts a page there without an address of its own), and the pages below a mount that isn't where the layers have it
theirs (four statements a mount, SQLite reading the drafted ones' documents one by one in its process); and the merged documents and routes enter the statement as `jsonb_to_recordset(convert_from(decode('<base64 JSON>', 'base64'),
'UTF8')::jsonb)`. In `Relation` they replace the layers' rows of their keys (those keys are already out of the
published branch); in `Effective` an overlay route (or a null path, meaning "no path in the stack") wins over every
other route of its (site, locale, entry). Without overlap the statements are unchanged. An overlay document's
`sys.updatedAt` is when the drafts and parts it reads last changed (as a layer's own draft document has it), never the
request's time, so preview reads of an unchanged stack agree and sort by `updatedAt` on when each entry last changed.

A **version overlay** (M24-B, [03](03-content-model.md#preview), [ADR 0037](../adr/0037-a-stored-version-overlay-for-published-changesets.md))
is stored, not built per request (built per request it grew linearly with its entries, to over 100 ms a read at 500 on Postgres).
The domain core writes it per (changeset, side, site, schema hash) whenever a preview token asks for it (each new token builds it
again), into tables of its own shaped like `draft_documents` and `draft_routes`, with tree places and the documents' sort keys, under a layer id derived from
that key; a read joins it through their indexes as it joins a layer, and the request's overlay limit doesn't apply. Its documents
come from stored versions (each part's live version on that side, replayed from the entry's publication events in log order)
projected as publishing projects them; its routes are today's path for every overlaid page, the last path in the route history for
a page the changeset took down, and none for an entry it created; its tree rows take their published sort keys, or the drafted place
of a page the changeset unpublished, and its entries count as overridden in the tree's walk. Both providers' published branch leaves
out the overlay's keys as well as the layers' (Postgres' `NOT EXISTS`, SQLite's `PreviewStack.Untouched`), or each overlaid entry
would read twice, and `RouteSql.Effective`'s route branches likewise. A stored overlay is derived, so removing it loses nothing: the
daily `previews.pruneOverlays` job (not destructive) removes one built for a schema hash no longer applied once no live preview
token names it, and one no token has asked for in `Aronia:Preview:OverlayRetention` (7 days; never less than the 24 hours a
preview token lives); a token whose overlay was built for a
schema hash no longer applied is refused with `conflict`/`previewOutdated`, and a new token builds it again.

*As built (M24-B1)*: the tables are `version_overlays` (the key, `built_at`, `last_used_at`; removed with its changeset),
`overlay_documents` and `overlay_routes` (with their indexes in SQLite's `Statistics.cs`);
the stored overlay is `StackOverlay.Stored` on a `StackSource` with `Versions`, which Postgres reads through a relation on the layer
id and SQLite copies into the stack's temporary tables with one `INSERT … SELECT` each. The builder is `VersionOverlayBuilder`, the
sides `PublicationHistory`.

A published-only preview reads the published source, not a stack with no layers: the stack's statement keeps Postgres from using the
sorted index, which made listings about 20 times slower in the M24 spike.

### Assets

| Table | Key columns | Notes |
|---|---|---|
| `blobs` | `sha256` (lowercase hex), `size`, `media_type` (sniffed), `storage_key`, `width`, `height`, `duration`, `metadata` (the upload's name, `locationStripped`), `created_at`, `created_by`, `last_uploaded_at` (when the same bytes were last uploaded again) | Content-addressed. Garbage-collected (`blobs.collect`) when no version, draft or conflict marker names it and it was last uploaded longer ago than the grace period. |
| `transform_cache` | `blob_sha256`, `params_hash`, `params` (the canonical render), `storage_key`, `media_type`, `size`, `created_at`, `last_used_at`, `pregenerated` (M10-B) | Optional, when transforms aren't delegated to a CDN. Cleaned up by last use (`transforms.cleanup`), except pregenerated AVIF preset renders; removed with its blob. |
| `removed_files` | `storage_key`, `blob_sha256`, `removed_at`, `pending` | Files whose row (a blob's or a transform's) is gone: written in the transaction that removed it, deleted from the blob store after it, then forgotten. A `pending` row is an upload's key written before the file is put and forgotten when its row commits, or the key of a removed blob that fell through to a sync source, which a fetch may still be putting; the collector takes it only after its grace ([10](10-platform.md#removing-files)). |
| `transform_queue` (M10-A) | `blob_sha256`, `params_hash`, `params`, `request` (the render), `queued_at`, `attempts`, `preset` (M10-B) | AVIF renders waiting for the background: queued when the AVIF budget was full (the request got WebP) or by `transforms.avif`'s preset sweep, rendered and removed by that job (after three failed attempts, dropped), requests' before the sweep's; at most `Aronia:Media:MaxQueuedTransforms` rows (the sweep fills half). |

### Identity and access

| Table | Notes |
|---|---|
| `users`, `user_logins` (OIDC), `passkeys`, `user_secrets` (password hash, TOTP) | A minimal built-in user store |
| `roles`, `role_permissions`, `grants` (user, role, site, subtree, types, locales) | See [09 Security](09-security.md). As built (M8-A), roles stay in configuration (no `roles` or `role_permissions` table, [09](09-security.md#effective-rights)) and `grants` has `user_id`, `role`, `source` (`assigned`, `provider:{name}`), `created_at`. The limits are columns, `site`, `subtree` (a page id), `types` and `locales` (`text[]`, null for every one) and `own_only`, with `limits_key` (a canonical text of them, `''` without limits) in the primary key (`user_id`, `role`, `source`, `limits_key`), so one role can be granted twice with different limits ([09](09-security.md#grant-limits-m21)). |
| `clients`, `client_metadata_cache` (CIMD), `authorizations`, `tokens` | The OAuth server (v0 had its own minimal tables, below; `clients` came with M8-B1) |
| As built (M7) | `users` (`id`: what grants are keyed by, the provider's email or its subject; `email`, `name`, sign-in times) and `user_logins` (`provider`, `subject` → user); `client_metadata_cache` (`client_id`, `document`, `fetched_at`, `expires_at`); `authorizations` (a connection: `user_id`, `client_id`, `client_name`, `scopes`, `audience`, `expires_at`, `revoked_at`; the `issuer` it was made at and `first_party`, decided at authorize time); `authorization_requests` (between `/oauth/authorize` and consent: `binding_hash` of the browser's cookie, `request`, `user_id`, `csrf`, ten minutes); `oauth_grants` (codes and refresh tokens by SHA-256: `kind`, `authorization_id`, `details`, `expires_at`, `used_at`, claimed with one `UPDATE … WHERE used_at IS NULL`). OAuth access tokens are `api_tokens` of kind `oauth` (`details`: `authorization`, `clientId`, `audience`, `userName`). Tokens made with them, or with tokens they made (the CLI sign-in's agent token, preview tokens), carry the same `details.authorization` and name their creator as `details.parent`; both are indexed, and revoking a connection revokes every token with its `authorization`. `retention.expired` deletes expired requests, grants and cached client metadata documents, and OAuth access tokens a day after they expire. In v0 there was no `clients` table: clients were their metadata documents ([ADR 0023](../adr/0023-v0-authorization-server-over-the-token-store.md)); M8-B1 added one for registered clients (below). |
| As built (M8-A) | `users` gains `invited_at`, `invited_by` and `disabled_at`; `grants` (above); `passkeys` (`credential_id`, `user_id`, `name`, `public_key`, `sign_count`, `transports`, `user_verified`, `backup_eligible`, `backed_up`, `attestation_object`, `client_data_json`, `created_at`, `last_used_at`: what ASP.NET Core Identity's `UserPasskeyInfo` holds); `user_secrets` (`password_hash`, `failed_attempts`, `locked_until`); `user_links` (invitation and recovery links by the SHA-256 of their secret: `kind`, `user_id`, `email`, `expires_at`, `used_at`, claimed with one `UPDATE … WHERE used_at IS NULL AND expires_at > now`); `user_flows` (a browser on an invitation or recovery page: `binding_hash`, `link_hash`, `csrf`, the passkey `ceremony` state); `authorization_requests.ceremony` (a passkey sign-in's state); `user_sessions` (`secret_hash`, `method`, `authenticated_at`, `expires_at`, `revoked_at`); `throttle_hits` (`key`, `at`, counted over a window). A user's rows go with them (`ON DELETE CASCADE`, connections included); `events` are indexed by actor id and payload `user` for the redaction on deletion. `retention.expired` deletes expired flows, sessions and throttle hits, and links a day after they expire. |
| As built (M11-A) | `users` gains `language` (the person's language for the host's pages and emails, `en` or `nb`, checked in the core; null for none chosen). `entries` gains an index on `(created_at DESC, id DESC)` for `entries.find`'s default order. |
| As built (M11-A2) | `entry_find_keys` (`entry_id`, `shared`, `locale`, `type`, `site_id`, `lifecycle`, `status`, `title_key`, `default_title_key`, `edited_at`), the sort keys of `entries.find` by last edit and title ([06](06-api.md#finding-entries)), indexed by type, lifecycle, view, locale and status in each sort's order. A row per part an entry not only in a changeset has, in two views: `shared` (as the shared drafts have it: the invariant part, and each variant published or with a shared draft) and not (as published: the invariant part and the published variants), with the part's status there, its title in the part's locale and in the entry's default locale (lower case, 200 characters, null without one) and the entry's last edit. Derived, never written by hand: `refresh_entry_find_keys(ids, types)` (a SQL function, the one definition) writes them from entries, parts, drafts, versions and documents; the content store notes the entries a transaction wrote (their shared drafts, parts, lifecycle, `created_in`, and, under the entry's lock, their documents) and the types a schema action rewrote, and calls it once at commit (a find in the transaction calls it first). The function sets `jit = off` for itself (#452): its estimate for some 50 entries can be above `jit_above_cost`, and compiling the statement took longer than running it. `sites` gains `default_locale` and `ordinal` (the code's order; null for a site no longer declared), kept by schema applies, which re-key the entries a change of either affects. `entries_created_in` indexes the entries a changeset made. The property suite derives the keys apart after every step (`Invariants.FindKeysSql`). |
| As built (M11-C) | `entry_find_keys` gains `editor` (the id of the part's last writer in the view: its shared draft's in the shared view, else its published version's) and `tree_parent` (on the shared invariant row of a tree page without a placement: the parent its shared draft names, the nil UUID at the top), indexed for `entries.find`'s `editedBy` by last edit and for `sites.tree`'s pages that aren't placed; `refresh_entry_find_keys` writes both. `tree_types` lists the content types whose pages sit in a site's tree (kept by schema applies). `draft_search_documents` (`layer_id`: the nil UUID for the shared drafts, else the changeset; `site_id`, `entry_id`, `locale`, `type`, `tsv`, `indexed_at`; GIN on `tsv`) holds the draft documents' search documents, kept by the search indexer beside `search_documents` and pruned when a changeset publishes or is abandoned (`entries.search`). Agent changesets' titles become empty (surfaces name them from their owner and client), and `versions.reason` takes `discard` (the checkpoint `drafts.discard` and `changesets.addEntry`'s `move` write first). A site's or a type's refresh of the keys (schema applies) takes the find-keys advisory lock exclusively and every writer's refresh at commit takes it shared, so neither reads what the other is replacing. *M11-C2*: both at commit, the last lock a transaction takes ([ADR 0022](../adr/0022-event-consumers-read-in-transaction-order.md#lock-order)): a schema apply holding entry, changeset or row locks never waits for it while a writer that waits for one of those holds it shared. |
| As built (M11-C2) | `draft_search_documents.entry_id` cascades on delete. Removing an entry a changeset made (`changesets.abandon`, `changesets.removeEntry`, a sync's set-aside) deletes its draft search documents first, and the cascade covers a search indexer that wrote one meanwhile; removing a changeset's content (publishing, abandoning, a plan or sync deleting an empty changeset) deletes the layer's rows with its draft documents, before the indexer prunes them. The property suite runs the indexer after every step and checks the draft search documents equal the draft documents that aren't tombstones. |
| As built (M12-A2; M12-B2) | `events_payload_owner` and `events_payload_from`: expression indexes on the id of a payload's actor member (`payload -> 'owner' ->> 'id'`, `payload -> 'from' ->> 'id'`), so deleting a user finds the events whose payload names them ([09](09-security.md#audit)). They are partial to references of kind `user` (`(payload -> '{member}' ->> 'kind') = 'user'`), which the deletion's statement repeats: a variant event's `from` locale, a string, stays out. |
| As built (M14-A2) | `drafts.sort_key text COLLATE "C"`: a tree page's **draft sort key**, on its shared invariant draft (`locale` ''), written with `parent_id` (`IContentStore.SetDraftPlaceAsync`) by `entries.create`, `entries.move` of a page that isn't placed, and publishing when a page leaves its placement (unpublished, it keeps the key it had); a placed page's draft key is unused. `drafts_tree (parent_id, sort_key) WHERE locale = '' AND changeset_id IS NULL` reads an unplaced page's siblings. `entry_find_keys.tree_key` repeats it beside `tree_parent` (`refresh_entry_find_keys`), and `entry_find_keys_tree` is now `(site_id, tree_parent, tree_key, entry_id)`, so `sites.tree` merges unplaced pages into the placed ones by key. Unplaced pages count as siblings for `after`/`before` and every new key (`Between` over placements and draft keys); publishing takes the draft key as a recorded key through `SiblingPlacer`, and a preview stack reads a layer's own invariant draft key, else the shared one (`StackPlacements`). *M14-A3*: choosing a key takes the parent's placement lock, an advisory lock per site, layer and parent (`IContentStore.LockPlacementAsync`, ADR 0022). *M14-A4*: the key and the parent moved out of the drafts into `draft_places` (below). |
| As built (M14-A4) | <a id="drafted-places"></a>**Drafted places.** M14-A2 and M14-A3 kept an unplaced page's parent and key on its shared invariant draft, and every path that drops a draft changing nothing (an edit undone or autosave, `drafts.discard`, the rebase after a changeset publishes an invariant change) deleted it with the place: the page fell to the site's top level and, published again, went last. `draft_places` holds the place in a row of its own: written by `entries.create` and `entries.move` in the shared draft, re-keys beside them, `entries.restore` (a key a sibling took), and publishing, which writes the parent and key a page had when it takes the page down (unpublished in its last locale, deleted) or moves or publishes it unplaced (a recorded move's key, a changeset's create's) and removes the row when it places the page (taking the key as a recorded one through `SiblingPlacer`). The row cascades with the entry (purge, a changeset's entry removed); deleting, restoring and abandoning a changeset keep it. It is written through `IContentStore.SetDraftPlaceAsync` and `DeleteDraftPlaceAsync` only; whoever chooses its key takes the parent's placement lock first (publishing writes the key a page already had, under the publish lock). `drafts.sort_key` and `drafts_tree` are gone, and so are the empty invariant drafts that carried a place (`InsertDraftIfAbsentAsync` with them). Readers: the entry loader (`LoadedEntry.SharedPlace`, its `CurrentParent` and `Created`, also through `GetEntryInputsAsync`, read with the placements in one statement), unplaced siblings (`GetDraftChildrenAsync`, `GetLastChildKeyAsync`, `draft_places_children`), `entry_find_keys.tree_parent`/`tree_key` (`refresh_entry_find_keys`, so `sites.tree`), and a preview stack's draft keys (`StackPlacements`). The route programs check every unplaced page has a keyed place under a parent outside changesets, that `sites.tree` shows it there, and that edits undone, discards and changeset publishes keep it (`Invariants.DraftPlacesSql`). |
| As built (M14-B) | `reference_index_to_page`: a partial index on `(to_entry_id, from_entry_id, from_locale COLLATE "C", draft, coalesce(from_changeset_id, nil), field_path COLLATE "C") WHERE published OR draft OR latest`, the keyset `entries.whereUsed` pages incoming references by ([06](06-api.md#where-used)). Draft checkpoints record the part's current tree parent (`versions.parent_id`): for the invariant part the drafted place's parent when the page has no placement, else its placement's (the draft no longer carries one since M14-A4), so a restored checkpoint and the history name where the page was. `entries.find` counts a deleted page's unplaced children from `draft_places` (`CountDraftChildrenAsync`, entries outside changesets that are still active). |
| As built (M14-B2) | `reference_index.id` (`bigint` identity) ends `reference_index_to_page`'s key, so where-used pages have a total order (two references can agree on everything else). Assets written without a title get their file's name as `sys.title` (the core's title since M14-B2). |
| As built (M8-A2) | `recovery_requests` (`id`, `email`, `base_url`: the issuer the request came in at, which the link points at, `requested_at`, `kind`: `recovery` for a request from `/auth/recover`, `invitation` or `invitationProvider` for an invitation, `adminRecovery` for an administrator's recovery link, plus the user, name, language, link expiry, inviter or administrator, who made it and the local developer flag the job needs): queued account emails for the `users.recovery` job, peeked oldest first, its user's row locked, then claimed by id and removed as they are handled (and by `retention.expired` after a day); `job_runs.trigger` may be `request` (a run queued by a request for work it left). No secret is stored: the job makes the link first. Deleting a user also rewrites `users.invited_by`, `user_links.created_by`, `api_tokens.created_by`, `clients.created_by`, `grants.granted_by` and `recovery_requests.created_by` that name them, and removes their `throttle_hits` and `recovery_requests` ([09](09-security.md#audit)). |
| As built (M8-B1) | `clients` (`id`: `dcr_…` or `svc_…`; `kind` `dynamic` or `service`; `name`; `metadata`: what a dynamic client registered, its `redirect_uris`, `grant_types`, `client_uri`, `logo_uri`, `scope`; `secret_hash` and `secret_display` for a service client's `arcs_` secret; `roles` and `scopes` its tokens act with; `created_by`, `secret_rotated_at`, `last_used_at`; `expires_at`: a dynamic client's end, a day after registering until a connection is made, then its longest connection's end, after which the `oauth.registrations` job removes it). `oauth_grants` gains the `device` kind (a device code by its hash, `user_code_hash` unique, no `authorization_id` until approved; `details`: client, scopes, audience, issuer, `interval`, `polledAt`, `state` pending, approved or denied) and `authorization_id` becomes nullable. `authorizations` are indexed by client and user (remembered consent, a client's connections). A service client's access tokens are `api_tokens` of kind `oauth` with no user (`details.clientId`, indexed; `roles` the client's). Personal and OAuth tokens made while their user's row exists name its creation time as `details.userSince`, and stop working when the row is gone or made again. |
| As built (M9-B1) | `changeset_reviews.voided_at`: an approval voided because the token it was given with was revoked (set in the revoke's transaction, and by `retention.expired` before it removes token rows; [09](09-security.md#approvals)), indexed by the approval's `actor ->> 'tokenId'` while not voided. `retention.expired` keeps a revoked OAuth token's row while a queued or running run, a scheduled changeset, a schema approval or an approval not voided names it. |
| As built (M8-C) | `api_tokens_session`, an index on a session-bound token's `details.session`, so sign-out (`POST /auth/signout`) ends a session's tokens with it (since M9-A they expire rather than being revoked). Passkeys added and removed from the account page use the `passkeys` table as it is. |
| As built (token lineage) | Every token made with another (personal, OAuth, service, read, preview) records it as `details.parent`; `api_tokens_parent` finds its children. `api_tokens_creator` indexes `created_by ->> 'id'` (a user's id, or a service token's `service:{token id}`): migrations `0015` (Postgres) and `0004` (SQLite) create it, revoke legacy tokens made by already-deleted or already-disabled users (or users with a `user.disabled` audit event, disabled and enabled again before upgrading) and their descendants, and void approvals given with revoked tokens (the next `retention.expired` sweep moves an approved changeset left without an approval back to `in_review`). A user-wide revoke and service-token chains find legacy rows through that index. Revoking a token, a connection, a service client's tokens, a session (`EndSessionAsync`), a user's access or a deleted user, or removing a site walks `parent` recursively through the indexes. Token creation and every token revocation take one transaction-scoped token lock (per schema; SQLite's single writer is the same lock) in a statement of its own before the statement that reads the creator or snapshots the revoke, so a revoke sees tokens committed before it got the lock and a creation sees a revoke that won (ADR 0022); schema actions writing `api_tokens` (a group rename, removing a site) take it before their writes. |
| As built (M9-B2) | `graphql_documents` (`id`: the lowercase hex SHA-256 of `document`, checked; `document`, `operations`, `registered_at`, `registered_by`, `schema_hash`: the read schema it was registered against; no stored `problem` (validity is checked against the schema served now when a document runs or is listed), registered by `graphql.registerDocuments` and read by id for `GET /graphql?id=` ([06](06-api.md#graphql)); rows never change. `retention.expired` removes a schema approval once another schema is applied (its plan can't run any more), which releases a revoked approver's token row. `changesets.list` for `approved` and `in_review` pages through the stored states (keyset on `updated_at, id`) until it has `limit` that show the asked-for state, reading each page's reviews, authors, drafts and changes in one query each. |
| As built (M8-B2) | `user_sessions` gains `stepped_up_at` and `step_up_method` (the session's last step-up: a passkey, the provider's multi-factor sign-in, the local developer) and `ceremony` (the step-up page's passkey state, used once); `clients` gains `registered_from` (an IPv4 address or an IPv6 /64, for the per-network cap on unused registrations); `changeset_reviews`, `changeset_authors` and `schema_approvals` (above). A token issued to a first-party session is an `api_tokens` row of kind `oauth` for the Authoring API with `details.session` (ADR 0025). |
| As built (mapped roles and passkeys that end) | `user_sessions` gains `passkey` and `step_up_passkey` (the credential ids it was started and last stepped up with), and `grants` gains `confirmed_at` (for a `provider:{name}` grant, the person's last sign-in through that provider; null for others), [09](09-security.md#mapped-roles-and-connections). |
| `api_tokens` | Personal access, service, read and preview tokens: `id`, `kind`, `token_hash` (SHA-256 of the secret, unique), `display` (prefix and first characters), `name`, `user_id`, `client`, `agent`, `scopes`, `roles` (a service token's grants), `site_id`, `details` (a preview token's stack, visibility groups, and the token's lineage: `parent`, `authorization`, `session`), `created_at`, `created_by`, `expires_at`, `last_used_at`, `revoked_at` |

### Platform

| Table | Notes |
|---|---|
| `events` | The append-only event log. `position bigint` (identity), `id`, `type`, `retention` (`draft`, `audit`), `entry_id`, `changeset_id`, `actor jsonb`, `payload jsonb`, `cache_tags text[]`, `at`, `tx_id xid8` (the writing transaction, `pg_current_xact_id()`). Positions are assigned before commit, so consumers read up to the oldest in-flight transaction (`pg_snapshot_xmin`) using `tx_id`. See [10 Platform](10-platform.md#event-log). |
| `consumers` | Each consumer's cursor in the event log (webhooks, indexers, cache purge, modules): `name`, `tx_id xid8`, `position`. The cursor is a (transaction, position) pair, the order consumers read in ([10 Platform](10-platform.md#event-log)). |
| `webhooks`, `webhook_deliveries` | Delivery attempts, backoff, responses. As built: `webhooks` (`name` unique, `kind` events or revalidate, `source` api or config, `url`, `events`, `sites`, `types`, `locales`, `headers`, `secret`, `enabled`, `failures`, `disabled_reason`); `webhook_deliveries` (`webhook_id`, `message_id` unique per webhook, `event_id`, `type`, `payload`, `state` pending, sending, succeeded or dead, `attempts`, `next_attempt_at`, `lease_until`, `last_status`, `last_response`, `last_error`, `delivered_at`) |
| `environment` (M10-B) | One row: `environment_id`, `name`, `kind`, `created_at`, `adopted_at`, `adopted_by`, `adopted_from` | The environment the database belongs to, stamped by the first host and re-stamped by `environment.adopt`; another environment's identity puts a host in restored mode ([11](11-dx-testing.md#environment-sync)). |
| `sync_sources`, `sync_entries` (M10-B) | `sync_sources`: `name` (a pull's source, or `push:{id}`), `direction`, `source_id`, `source_name`, `source_kind`, `cursor`, `pending_changeset`, `caught_up`, `last_synced_at`, `last_published_at`; `sync_entries`: `(source, entry_id)`, `hash`, `state`, `conflict`, `synced_at` | What a target keeps of its sync sources: the cursor in each one's change feed, the sync changeset being written or waiting, and per entry the published state's hash and state the last sync left (the three-way check's base) and whether it was left as a conflict ([11](11-dx-testing.md#environment-sync)). The bases are shared by source environment id across a pull's row and a push's `push:{id}` row; cursors, pending changesets and pending bases stay per row. An older settlement never overwrites a newer recorded base. `caught_up` is true when the last sync read the source's feed to its end for its sync changeset, kept after that changeset publishes; false otherwise (more pages remain, an empty changeset was removed, the changeset was abandoned or failed, or a reset cleared sync state). A blob a pull recorded without its bytes has `metadata.fallthrough` (source, asset, name), until `sync.fetchFiles` finds its bytes in the blob store and removes it. |
| `forms_submissions` | The forms package's submissions: `id`, `site_id`, `locale`, `form_id`, `form_title`, `answers` (the answers by input key with the labels and option labels as they were, and a checkbox's agreed text), `summary` (first three non-empty answers: label and first line up to 120 characters, choice labels, no checkboxes), `received_at`, `delete_at`, `normal_delete_at`, `spam`, `handled_by`, `handled_at`, `success_message`, `success_page` | Made by the package at startup, not a system migration. Every read leaves out rows with `delete_at <= now`; `forms.prune` removes them. Marking spam sets `delete_at` to the earlier of `normal_delete_at` and 7 days after the marking; marking it not spam restores `normal_delete_at`. No foreign keys: a deleted form's submissions stay until their time is out. |
| `forms_recipients` | The forms package's recipients: `form_id`, `site_id`, `position`, `email` | Made at startup, not a system migration. At most 50 plain addresses by form; `forms.prune` removes rows whose entry is gone for good, and those of a form deleted over a day ago (its newest `entry.deleted` event) with no submissions left, taking the entry's lock and checking again before the delete. |
| `sync_pending_bases` (M10-C1) | `(source, changeset_id, entry_id)`, `hash`, `state`, `content` | The hash, state and comparison state of the item sync wrote for each entry sync wrote into a sync changeset, recorded as it writes them: the bases the next sync takes after a person publishes it, never a reviewer's further edit; no blob metadata or signed access is kept, and the rows go when the changeset is abandoned or settled ([11](11-dx-testing.md#environment-sync)). |
| `jobs`, `job_runs` | Postgres-backed jobs (see [10 Platform](10-platform.md#jobs)). As built: `jobs` (`name`, `next_run_at`, `state`: a job's own state between runs since M10-B, such as the AVIF preset sweep's cursor; the declaration lives in code); `job_runs` (`job`, `concurrency_key`, `trigger` schedule, manual or request, `state` queued, running, succeeded or failed, `actor`, `attempts`, `not_before`, `lease_until`, `started_at`, `heartbeat_at`, `finished_at`, `result`, `error`) |
| `idempotency_keys` | `(actor, key)` → the stored response (without a secret it showed once), kept for 24 h: `operation`, `request_hash`, `result` (null while an operation that acts outside Aronia has claimed the key before acting), `created_at`, `expires_at`; written in the operation's own transaction, so a key runs once. An operation with effect `External` claims its key (and its confirm token, when it has one, in the same transaction) before it acts, and records `result` when its own transaction commits; a claimed key without a result is a call still running or one that failed after the claim, which may already have acted outside Aronia and never acts under that key again |
| `runs` | Long-running operations: `id`, `operation`, `actor`, `state`, `input`, `checkpoint` (written with each chunk), `progress`, `result`, `problem`, `cancel_requested`, `attempts`, `lease_until`, timestamps (`finished_at` is cleared when a run goes on; `ended_at`, when it last ended, isn't, and says whose turn it is) |
| `run_plans` | The plan a run applies: `run_id`, `plan`; read once when a worker takes the run up, removed with it |
| `tree_versions` | `(site_id, locale)`, `version bigint` | Counts the `r:{site}:{locale}` tags the event log has seen (written with the event, in its transaction), so a tree page's `meta.treeVersion` changes whenever its tree may have. Kept when a site is removed ([04](04-schema.md#removing-a-site)), so a site of the same id added later never matches an old cursor |
| `system_keys` | `name`, `value bytea`, `created_at`: secrets the system makes for itself, the same on every replica (the Query API's cursor key when `Aronia:Query:CursorKey` isn't set; M4-B). The first caller to need one makes it; callers racing it all get the key that was made. The host with the CMS makes those that readers need at startup, as a [site-only host](02-architecture.md#a-database-user-that-may-only-read) can't |
| `data_protection_keys` | `name` (the key element's friendly name), `xml`, `created_at`: the ASP.NET Core Data Protection key ring, read and written by every replica, and only read by a site-only host (the v0 gap phase; [09](09-security.md#identity)). Rows are only inserted; Data Protection ignores expired keys. |
| `confirm_tokens` | `token_hash`, `actor`, `operation`, `input_hash`, `state_hash`, `created_at`, `expires_at`, `used_at`, `result` (the first call's, returned to repeats), `sent_hash` (the input as the call that used the token sent it, when it named an entry by path or URL) | Single use. A real call claims its token with one `UPDATE … WHERE used_at IS NULL RETURNING`, so it runs exactly once across replicas. An operation with effect `External` commits `used_at` without a result before it acts (a short transaction of its own), and records `result` when its own transaction commits; `used_at` without `result` is a call still running or one that failed after the claim, which may already have acted outside Aronia: check there (for a webhook, at its receiver) before confirming again with a new dry run. |

## Transactions and concurrency

- Read operations run in a read-only `REPEATABLE READ` transaction, so a read made of several statements sees one
  snapshot.
- A unique violation is mapped to the typed conflict it means (`entryExists`, `routeTaken`, otherwise
  `concurrentChange`), never a 500.
- Writes run in `READ COMMITTED` transactions with explicit locks on the entries and changesets they change
  (advisory locks, see the lock order below). Deadlocks retry automatically with backoff in the operation executor, as do serialization failures (four attempts; a plan's run then goes on
  later, as after an interruption). A wait for what another transaction holds is bounded and answered, not retried
  ([ADR 0022](../adr/0022-event-consumers-read-in-transaction-order.md#waiting-730)).
- **Work before the transaction.** A write operation may have a preparation step (`IOperationPreparer`: `sync.fetchFiles`
  asks sync sources for files, `uploads.create` puts its file in the blob store, `webhooks.test` posts its test delivery).
  The executor runs it once per call, after authorization, validation, an idempotency key's replay and the confirm
  token's check (an operation with effect `External` first claims its key and token in a short transaction of its own),
  before the transaction opens and outside the retries, and hands its result to the handler
  (`OperationContext.Prepared`). It holds no connection or lock while an HTTP call, a file read or a blob store waits;
  it writes no content, though an upload records its pending file key and touch a blob row in short transactions of its
  own ([10](10-platform.md#removing-files)). What it read may be stale by the time the handler writes, so the handler
  checks again whatever its writes depend on (`sync.fetchFiles` touches each blob by its key and forgets where it falls
  through only for the row it fetched; `uploads.create` names the key it put or touches the row that is there).
- **The publish lock.** Every operation that changes published state takes one global transaction-scoped advisory
  lock (`pg_advisory_xact_lock`) before it validates ([ADR 0019](../adr/0019-global-publish-lock.md)). Row locks
  protect single parts, but not rules that span entries: required references, `[Unique]` and validation against
  scheduled changesets. Draft writes and plan application don't take the lock, except a shared-draft tree create,
  duplicate or re-key, which writes a drafted place a changeset publish reads and takes the publish lock before its
  entry locks, so it waits behind an in-progress publish as a move does.
- **Approval drops.** An operation that changes shared publishing state marks the affected entries and, after its
  writes, checks only approved changesets holding one of them or a tree descendant under their row locks (last in the
  lock order, in id order); a cheap existence check skips that lookup when no changeset is approved. An approval that
  no longer matches the changeset's content hash moves the changeset back to `in_review` with
  `changeset.approvalDropped`.
- **Optimistic concurrency at the API.**
  - Writes to a draft take the draft revision the caller last saw (`If-Match` / `baseRevision`). Patches merge
    when the top-level fields they touch are unchanged since that revision; otherwise they are a `conflict`.
  - Changesets carry a row version, and approvals bind to `content_hash` (`changeset_reviews`).
- **Dry runs** execute the real operation in a transaction and roll it back
  ([06 API](06-api.md#dry-runs)). There is no simulation code path. A simulator that re-implements the rules would be
  large and would drift from them.
- **Publishing** holds the publish lock, then locks the affected entries in a stable order (entry id), so it doesn't
  deadlock with concurrent draft writes. A publish that changes a tree page's path (a slug change or a move) also
  locks the page's published descendants (their routes and documents are rewritten) before its first write.
- **Lock order, as built.** Entry and changeset locks are transaction-scoped advisory locks keyed by the id, not
  row locks: a row lock assigns a transaction id, and event order per entry depends on a transaction getting its id
  only after the writers it waited for ([ADR 0022](../adr/0022-event-consumers-read-in-transaction-order.md)). Every
  entry lock is taken before the transaction's first write (the store throws otherwise). Changes to published state:
  the publish lock, then the changeset (exclusive), then the entries in id order, then the writes. Draft writes into a
  changeset: the changeset (shared, so a schedule or publish of the changeset waits for them, and they wait for it),
  then the entry. Draft writes to the shared draft lock only the entry. An agent's first write, when it has no open per-client changeset yet, takes an advisory lock on its owner key
  first (serialising the agent's first writes), looks again, and only then locks the entry and creates the changeset,
  so a concurrent first write finds the new changeset and locks it in the usual order. The due-work worker takes
  the publish lock, then the lock of a changeset it joins, then the entries it locks in one entry lock.
- **Very many entries.** Every transaction that locks entries also tries for, in the same statement, a share of one lock that covers them all, and
  without one gives up and runs again later. One that comes to more entries than a quarter of Postgres' lock table takes that lock exclusively instead of one per entry
  ([ADR 0022](../adr/0022-event-consumers-read-in-transaction-order.md#many-entries-179),
  [what it means for a deploy](02-architecture.md#very-many-entries-at-once)).
- **A user's access (M8-B1).** Every write a user makes through the operation executor first takes a shared advisory
  lock on the user (before any other lock or write, so it assigns no transaction id), then checks that the token it came
  with still exists and isn't revoked. `users.delete` takes that lock exclusively before anything else, so it waits for
  the user's writes in flight and then deletes what they made; the authorization server locks the user's row
  `FOR KEY SHARE` before issuing a token (a deletion locks it `FOR UPDATE`).

## Document heads

A stored document is mostly its fields, and much of what is read isn't one: a title, a URL, a date, a page's parent, a reference's stub.
Postgres keeps a document of more than about 2 KB compressed and out of line, and unpacks all of it each time an expression reads something
from it; SQLite reads its pages and parses it again. So `published_documents`, `draft_documents` and `overlay_documents` have a second column,
**`head`: the document with `fields` cut to an asset's `blob`, `alt` and `decorative`** (null where it has none), which are what a stub shows of fields. A document
without a `fields` object, as a tombstone's, is its own head. (#354)

- **It is generated by the database** (`GENERATED ALWAYS AS … STORED`; `document_head(doc)` on Postgres, `DocumentHead.Sql` on SQLite), not written
  by the stores. Documents are written by publishing, drafts, overlays, schema actions and URL rewrites, some in SQL that changes `doc` in place. None of them can leave the head behind.
- **What isn't a field is read from `head`, never from `doc`:** filters by `title`, sorts and filters by `createdAt`, `updatedAt` and `firstPublishedAt` (`publishedAt` has a column of its own), stubs, breadcrumbs, the tree, titles in the admin's
  lists, and everything but `fields` in a document cut to a selection. Sorting by `title` or a `[Sortable]` text field reads `sort_keys` ([Sort keys](#sort-keys-497)), not `head` or `doc`, so it follows the language's alphabet. A selection that names no stored field doesn't open the document.
- Preview relations carry both columns through their `UNION ALL`; the rows a request's overlay sends get their head in the statement, by the same function.
- Expression indexes of fields and the EF Core bridge read `doc` as before.

**LZ4.** On Postgres `doc` is compressed with LZ4, which unpacks about three times faster than pglz, the default, for tables some 10 to 20 % larger. The setting is for new values
only, and a value that is copied keeps its compression, so the migration writes the documents there again. A server built without LZ4 (the migration
looks at what `default_toast_compression` accepts) keeps pglz and gets the heads alone. To restore a dump on such a server, use `pg_restore --no-toast-compression`.

**Stop every host of the older version before this upgrade on Postgres**, site-only ones too, and start the new version then; the site is down meanwhile. The migration writes the three tables anew, which
a transaction with an older snapshot can't read: a listing or a tree of an older host that waits for the rewrite finds the table empty when it is done, and answers with no entries or a 404, which caches can keep.

**What the migration takes on Postgres.** Heads and compression come from one rewrite of each table with its indexes, at about 130 MB of table a second on a fast disk
(40 MB in 0.3 s). It reads and writes about the tables' size, needs that much free disk until it commits, and locks the three tables meanwhile. A view of a site's own that reads `doc` makes it fail,
which leaves the database as it was: drop the view first, and make it again after. Once it commits, the migrator runs `VACUUM (ANALYZE)` on the tables, outside any transaction, since a rewritten table has no statistics of its new columns and
answers nothing from its indexes alone until then. If that fails, the host logs a warning and starts: only the speed of some reads suffers. It isn't tried again, nor done later if the host is stopped before it: run it yourself then.

Measured on Postgres 18, per row in microseconds, before → after (the documents in memory, the best of 15 runs):

| Document | Tables | Title and URL | One field | Whole, as text |
|---|---|---|---|---|
| 1 KB, not compressed | 3.3 → 3.3 MB | 0.1 → 0.1 | 0.2 → 0.1 | 2.5 → 2.5 |
| 5 KB | 5.7 → 6.8 MB | 15 → 0.1 | 10 → 3 | 20 → 13 |
| 23 KB | 12.3 → 13.9 MB | 59 → 0.2 | 34 → 11 | 78 → 43 |
| 113 KB | 15.5 → 18.4 MB | 386 → 0.2 | 196 → 73 | 416 → 278 |

**On SQLite** the tables are made anew, as SQLite can't add a stored generated column: about their size in the write-ahead log and in the file, whose old
pages are used again. Views of a site's own over them, and triggers on other tables that name them, make the
upgrade fail, which leaves the file as it was: drop them first. **Indexes and triggers of a site's own on these three tables go with the old tables**,
without a word (the content model's indexes are made again). Make them all again after the upgrade; the copy from before it has their SQL. `head` comes before `doc`, which is last, since a row is read from its start. It helps there too, and more
the longer the documents are. Per row, in microseconds, before → after (SQLite 3.53, everything in memory):

| Document | Stub | Breadcrumb | Cut to no fields | Cut to one field | Sort all rows by title |
|---|---|---|---|---|---|
| 1 KB (2 000 rows) | 7 → 3 | 5 → 4 | 6 → 5 | 12 → 15 | 6.2 → 3.5 ms |
| 4 KB (2 000 rows) | 8 → 3 | 6 → 3 | 8 → 4 | 14 → 14 | 8.6 → 2.2 ms |
| 20 KB (1 000 rows) | 14 → 2 | 15 → 4 | 21 → 4 | 26 → 28 | 13.5 → 1.4 ms |
| 100 KB (300 rows) | 80 → 2 | 101 → 3 | 89 → 3 | 196 → 174 | 32.3 → 0.5 ms |

### Sort keys (#497)

A document's titles and `[Sortable]` text fields sort by the language's alphabet, not by the database's default collation
([ADR 0040](../adr/0040-sort-keys-for-the-languages-alphabet.md)). The keys are made in the core (`Aronia.Content.SortKeys.Of` and
`DocumentSortKeys`), never in SQL: `{"sys.title": key, "field": key, …}` holds the title's key and one key per `[Sortable]` text field of the
entry type (the one rule `FieldSchema.SortsByKey`: kind text and `[Sortable]`), each from the document's value in its own locale (a missing or empty
text has the empty key `"!!"`). A retired sortable text field still has a key until it is pruned. Numbers, dates, enums, slugs and references keep
their values and existing indexes. Keys are compared as bytes, so Postgres `COLLATE "C"`, SQLite `BINARY` and ordinary ordinal comparison agree, and
every language mixes in one list.

- `published_documents`, `draft_documents` and `overlay_documents` have a nullable `sort_keys` column (jsonb on Postgres, JSON text before `head` and `doc` on SQLite;
  tombstones leave it null). It stays out of `doc`, so ETags and API answers don't change. Every writer of a document sets it from the document it writes: publishing,
  drafts and draft projections, stack overlays, and stored version overlays. Before the startup rebuild has filled older rows it is null. Rebuilds read a field's value
  under any key it is read from (its current key and earlier keys, and not ones history gave to another field), the same rule its documents are read by.
- `entry_find_keys.title_key` and `default_title_key` hold the title's key (null without a title), instead of the old lower-cased, 200-character title prefix. On Postgres both
  columns are `COLLATE "C"`; on SQLite they compare `BINARY`. `refresh_entry_find_keys` copies the stored title keys from `draft_documents`/`published_documents`, and the
  SQLite key refresh makes the keys in C# from the titles its one statement reads. A draft document that exists (not a tombstone) supplies the key, even when its title is null, empty or only
  ignorable characters (null, untitled, when its title has the empty key); only a missing draft document falls through to the published one. A changeset view's entry with no draft document has its title worked out in SQL,
  then its key made in C# before the title sort's page statement.
- The startup marker is `system_keys.sort.keys` = `v{SortKeys.Version}:sys.title|type:field,…;…|blankTitle=none`, naming every type's sortable text fields (sorted) and the title rule (#669).
  `SortKeysStartup` runs after the schema plan, in a transaction of its own, and compares the marker with the applied model's; when they differ it recomputes
  every row of the three tables in batches of 1 000 (reading each type's own title and sortable fields) and refreshes `entry_find_keys` in batches of 1 000. Postgres holds an
  advisory lock, so one host rebuilds and the next waits and finds the marker; SQLite's single writer takes turns likewise. Its commands have no timeout. An interrupted
  transaction leaves the old marker and keys as they were. A site-only host doesn't write; `SchemaFollower` waits for the applied model's marker before it reports ready,
  as it waits for the shared system keys. A host learns of a newly applied model up to ten seconds late: what it writes before that has no key for a field that just became
  `[Sortable]`, and sorts as one without a value until it is written again.
- Schema plans: adding, removing or renaming `[Sortable]` (or pruning a field) adds a `refreshSortKeys` action for the type, which recomputes that type's document
  keys in batches in all three tables (only that type's sortable fields are extracted), plus the index actions; in the apply order the keys are filled before a
  key index is made over them. A plan applied when the keys were current records the marker for its model; when they weren't (a
  database from before fields had keys) the marker stays old so the startup rebuild fills every field.
- `published_documents_title` indexes a site's and type's documents in a locale in the title's key order:
  `(site_id, type, locale, (nullif(sort_keys ->> 'sys.title', '!!') COLLATE "C"), entry_id)` on Postgres, the same expression with SQLite's JSON path and `COLLATE BINARY`
  on SQLite. It serves `sort=title` in both directions. Each `[Sortable]` text field has `aronia_s_{type}_{field}`: on Postgres
  `(site_id, locale, (nullif(sort_keys ->> 'field', '!!') COLLATE "C"), entry_id)`, on SQLite the same with its JSON path, `COLLATE BINARY` and the value index's
  trailing `entry_id, visibility`, partial on the type. A field that is also `[Filterable]` keeps its value index `aronia_f_{type}_{field}`; a field that is only
  `[Sortable]` has no value index (so a value longer than a value index holds publishes). Names are cut and hashed to Postgres' 63 bytes. The existing
  `entry_find_keys` title indexes serve `entries.find`; they order by the key's bytes.

## Indexes worth calling out

- `versions (entry_id, locale, number desc)`, `versions (changeset_id)`, and `versions (changeset_id) WHERE kind = 'published'`.
- `reference_index (to_entry_id)` for where-used; a partial index for published versions.
- `routes (site_id, locale, path)` unique where `kind = 'canonical'` (and full-path); partial indexes on
  `(site_id, locale, path)` for anchors, prefix redirects, redirects and full-path routes: resolve enumerates the
  request path's prefixes in code and matches `path = ANY(…)`, so no lookup scans the table. Two reference prefixes of
  one key can't share a path (`routes_anchor_path`, an exclusion constraint checked at commit).
- `placements (tree_path text_pattern_ops)` for subtree queries; `(site_id, parent_id, sort_key)` for ordered children,
  unique (`placements_sibling_key`, deferred to commit: a publish may give a page a key another page of it gives up
  later in its writes).
- `published_documents (site_id, locale, parent_id, sort_key, entry_id)` where `sort_key` is set
  (`published_documents_tree`): the tree's walk, a range of a parent's live children in a locale in
  order. `routes (site_id, locale, entry_id)` where canonical (`routes_canonical_entry`) serves the routes listing's
  pages.
- `routes (anchor_route_id, path)` for routes below an anchor; `(anchor_entry_id)` for a referenced entry's anchors.
- `published_documents (site_id, type, locale, published_at desc, entry_id)` for default listings; generated
  expression indexes for `[Filterable]` fields and `[Sortable]` fields that aren't text, named after the manifest
  field so plans can manage them (`aronia_f_{type}_{field}`: btree on `(site_id, locale, doc->'fields'->field)` for
  scalars, GIN for references and lists, partial on the type), and key indexes `aronia_s_{type}_{field}` for
  `[Sortable]` text fields (`sort_keys ->> field`, then the entry id, [Sort keys](#sort-keys-497)). An entry of a btree
  value index in Postgres has at most 2 704 bytes, and compresses only some texts, so an indexed value text has at most
  2 048 (`FieldValues.MaxIndexedBytes`, as a path has), on SQLite too: publishing and schema plans see to it
  ([04](04-schema.md#editor-and-query-metadata)). A sortable text field's key index is on its bounded key, not its value, so
  only a field with a value index (`[Filterable]`, or a `[Sortable]` slug) and a keyed singleton's key have that bound.
  The GIN indexes hold hashes, and sort keys, `entry_find_keys`' included, are bounded by their own 120-character cut. A new index over text someone writes needs a bound too.
- `draft_documents (layer_id, entry_id)`, and `draft_routes (layer_id, site_id, locale, path)`. Layers are small, so
  preview filters and sorts them without expression indexes. A layer that renames a page or a mount has a route for every page
  below it, though, so its own mounts have an index too: `(layer_id, site_id, locale, anchor_key) WHERE kind = 'mount'`.
- `search_documents USING gin (tsv)`, the same on `title` and `title_words`, and `(type, locale, entry_id)` for a search of some types; HNSW on `embedding` when vector search is enabled.
- `draft_documents ((head->'sys'->>'parent'))`: the drafted children of a page.
- Field indexes on scalars are built on `NULLIF(doc->'fields'->'key', 'null'::jsonb)` (M4-B), so a `null` field sorts like a missing one and the listing expressions match the indexes.
- `events (position)`, `(tx_id, position)` for consumers, `(entry_id, position)` for an entry's history, `(changeset_id, position)` where `changeset_id IS NOT NULL` for `events.list`'s changeset filter and `(substr(actor ->> 'client', 1, 200), position)` for its client filter (the first 200 characters, since a client name has no length limit of its own; the query compares the prefix and the full value). A migration that builds one on `events` holds writes to it while it reads it.

## Migrations of the system schema

- A change to the system schema is a migration in **both** providers: the next file in `src/Aronia.Postgres/Migrations` and in
  `src/Aronia.Sqlite/Migrations`, unless it concerns something only one of them has (a setting of a Postgres function, say). What follows is Postgres's; SQLite's applied versions are in a `system_migrations` table too, with the highest in `user_version`, and the host copies the file before it applies one. Both apply whichever of their files a database lacks, by its own number: two made on branches side by side run in whichever order they were merged.
- Plain SQL files embedded in `Aronia.Postgres` (`Migrations/0021_baseline.sql`, …), numbered, and applied at startup under an advisory lock. The first is a baseline that the migrations before it were squashed into, after 0.1.0-preview.19, and it keeps the number of the last of them (`0021_baseline.sql`; SQLite's `0009_baseline.sql`). So a fresh database records that version, one that has them all goes on from it with nothing to do, and one that lacks some is refused with a message to start 0.1.0-preview.19 on it first. From here on migrations are append-only: a change is a new numbered file, never an edit of an applied one. Applied versions are recorded in `system_migrations`. The migrations run with `search_path` set to the Aronia schema, so table names in SQL are unqualified. They are
  forward-only and each one runs in a transaction. There are no down migrations. Backups are the rollback, and a version that finds a migration it doesn't know refuses to start ([02](02-architecture.md#rolling-back-aronia)). An index a
  migration builds is therefore never `CONCURRENTLY`: it holds writes to its table while it reads it, at startup, before
  the host serves (one replica in v1). A migration that builds one on a large table (`events`, `versions`) says so in its
  row above, with what the build reads.
- Indexes for `[Filterable]` fields are managed by schema plans, not by system migrations. They are created while
  the plan is applied. Running `CREATE INDEX CONCURRENTLY` outside the plan's transaction, as a tracked job, comes
  after v1.

## Retention and maintenance

| Data | Default retention |
|---|---|
| Published versions | Forever |
| Draft checkpoints | 90 days (the last checkpoint before each publish is kept as the published version's parent) |
| Redirects from route history | 3 years (an anchor's prefix redirects too: when nothing is below the anchor any more they become fixed ones to its last path; a page's redirects below an anchor's earlier paths end when those paths' prefix redirects do, or would have if another anchor hadn't come to the path) |
| Events in the `audit` retention class | Forever (they are the audit trail); payloads of personal data are redacted on user deletion |
| Events in the `draft` retention class (`entry.draftSaved` and the like) | 90 days, matching draft checkpoints. They also say which layer a `baseRevision` was written in ([06](06-api.md#concurrency-and-idempotency)): one older than this is no longer checked for that |
| Webhook deliveries | 30 days |
| Job runs | 30 days |
| Finished runs of long operations, with their input (a plan's content) | 30 days |
| The assistant's tokens per person and day | 90 days, or until the user is deleted |
| Idempotency keys | 24 hours (a claimed key with no result expires with it) |
| Form submissions | 30 days (the host sets the default and maximum; a form may ask for less; suspected spam is deleted 7 days after it was received or marked, or earlier when the form's retention is shorter) |

As built (M6-A), the table is applied by declared, non-destructive jobs ([10 Platform](10-platform.md#jobs)):
`retention.expired` removes expired idempotency keys (claimed ones without a result included) and confirm tokens every five minutes (both are useless once
expired; since M9-B1 it first voids approvals given with revoked tokens, and keeps an OAuth token's row, revoked or not, while
stored work names it); `retention.prune` (daily) removes `draft`-class events after `Aronia:Retention:DraftEvents` (90 days),
finished webhook deliveries after `Aronia:Retention:WebhookDeliveries` (30 days), finished job runs after
`Aronia:Retention:JobRuns` (30 days), and redirects from route history once they expire. Draft checkpoints are removed
by the destructive `versions.prune` (daily) after `Aronia:Retention:DraftCheckpoints` (90 days), except the ones a
published version names as its parent, a part's newest version, and a layer's newest checkpoint while the layer has a
draft of the part (two statements: lock the candidates `FOR UPDATE SKIP LOCKED`, then delete those still prunable on a
fresh snapshot). The destructive `runs.prune` (daily) removes runs that finished more than `Aronia:Retention:Runs` (30 days) ago, with the plan
each was given; a run that waits or runs stays, and the same plan applied after its failed run is gone starts afresh ([06](06-api.md)). `blobs.collect` (destructive)
removes unreferenced blobs and `transforms.cleanup` unused cached transforms, rows first and files after ([10](10-platform.md#removing-files)). `system.reset` clears content and what is
derived from it or names it (search documents, the event log and consumers' cursors, runs, idempotency keys, content
migrations' records, which name their changesets, and the sync state in `sync_sources`, `sync_entries` and
`sync_pending_bases`), drops webhook deliveries not yet sent, and starts the event log again with `content.reset`; not
webhooks, jobs, `tree_versions` (counters that only go up: the reset's event moves them), or blobs (blobs.collect
removes those nothing references any more) ([11](11-dx-testing.md#the-local-dev-loop)).

Maintenance work runs as **declared** jobs (see [10 Platform](10-platform.md#jobs)), each marked destructive or not.
None of them runs on a restored database until an operator enables the scheduler for that environment, unless the job sets
`RunsWhenRestored = true`. Form submissions are removed by the destructive `forms.prune` job (daily, and on a restored
database too); its result holds only counts.
