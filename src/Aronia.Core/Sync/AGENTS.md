# Environment sync

- While sync applies a page's steps, `OperationContext.KeepsDeletedReferences` lets `ReferenceResolver` accept a
  reference to an entry deleted here, as the source has it; publishing judges required references. Only those steps
  set it (reset in `finally`): never widen it to ordinary writes or plans.
- Sync bases (`sync_entries`) are shared by source environment id across every `sync_sources` row of it (a pull's
  configured source name and a push's `push:{id}`): compute the keys once per call (`BaseKeysAsync`), read the newest
  base by `SyncedAt` across them (`BasesAsync`), and write every settled base to all of them with its own time
  (`UpsertBasesAsync`): an immediate write is now, a settled changeset's is its `PublishedAt`, a settled base
  replaces a stored one only when it is at least as new, and the store keeps the newer row when an older one arrives.
  Cursors, pending changesets and pending bases stay with their own row.
- Environment sync (M10-B, `src/Aronia.Core/Sync`): `SyncApplier` applies pages as plans through `PlanExecutor`, after
  locking every entry the steps touch and before anything is written (blob rows for fall-through included; read blobs
  with `GetBlobAsync`, not the key-share-locking `GetBlobsAsync`, before those locks). Publishing a sync changeset is a
  separate step at the start of a call (`FinishAsync`), so the publishing pipeline takes its locks first.
  `ApplyPageAsync` sets `ctx.MovesUnderCreatedParents` for its plan steps only: a sync page may move a page under a
  parent the same changeset creates, which its own reviewer's move is still refused. `Steps` puts moves last so every
  create and visibility change is recorded before a move runs; `Visibilities.AffectedAsync` reads a created parent's
  visibility as the layer has it, or sync sees a false widening and asks to confirm. Tests run two
  hosts (`SyncTests`: the source with `listen: true`, the target configured with its URL and a `content:read` token);
  the source's feed trails its commits, so wait on `sync.changes` after the target's cursor before pulling.
  For an item whose entry is in the open changeset, the reviewer check (`pending_bases` against the changeset's
  state) comes first: a conflict keeps exactly what the changeset had. The same item is left alone (and keeps an
  approval); otherwise the whole entry is taken out first (drafts, recorded changes, pending base, projection, as
  `changesets.removeEntry` does) and the item is handled from the published state. So a source that reverses or changes
  again what an open sync holds is compared with what is published. An entry created in the changeset is written over
  while the source has it live (only languages the source no longer has leave). When the source no longer has it live,
  the closed set of it, its referrers and pages under it leaves after the page's own steps: reviewer work in that set
  blocks it and makes the created entry a `changedHere` conflict, while sync-written members that only go because of it
  are set aside and reported, except an entry already settled as unchanged here (its reference the source cleared,
  or its end time already passed here), which leaves without a report (#1054). Remove the set as one (`RemoveChangesetEntriesHandler`), so cycles and references within
  it don't refuse it, and record pending bases only for what is in the changeset afterwards. The changeset's exclusive
  lock is taken before reading its state; one no longer open by then makes the call run again (`RunAgain`), so it is settled first. Before the plan, the
  applier restores deleted entries in the changeset (`EntryLoader` lets a layer that records an entry's restore draft
  it), forks parts unpublished here into it (`changesets.addEntry` from shared) and removes pending drafts the page
  replaces; anything it writes before `PlanExecutor.ApplyAsync` comes after `PlanExecutor.LockAsync` and after every
  entry, placement and changeset lock, and a settlement of a changeset a person published (`SettleAsync`) is written
  after the page's locks too. `sync.fetchFiles` (`aronia sync files`, #196) fetches every blob that still falls through (`metadata.fallthrough`)
  and that its asset uses, a page a call: `FetchSyncFilesPreparer` reads the rows and fetches before the executor opens the
  transaction (`IOperationPreparer`, `OperationContext.Prepared`: slow work that writes no storage, once per call), and the handler
  only writes (touch, `removed_files` for a blob collected meanwhile, removing the metadata). A restricted asset's file is fetched
  with the `access` the source's `sync.changes` signs for the source's `Token` (`SyncBlob.Access`).
  `FinishAsync` validates an open changeset first and removes the entries publishing's problems name
  (`ProblemException.Entry`, set by `Publisher.ValidateAsync` and `Routing.PlanAsync`), then publishes on the next
  step. `sync.readPersonalData` is an explicit permission (`Permissions.Explicit`: `*` doesn't stand for it; the local
  developer holds it); a test source that should send personal data runs in development or grants it in a role.
  Each page sync writes records, for the entries sync itself wrote, the base they will have once their changeset
  publishes, hash, state and the written item (`sync_pending_bases`, from `Publisher.Prepare`); only those rows are
  upserted. Never record a reviewer's entry or further edit: settlement for a person's publish and for the sync's own
  publish step takes only those pending bases; an entry sync didn't write keeps its earlier base (or none), a
  reviewer's further edit of a written one stays a conflict, and an entry with no earlier base gets none. Before a page
  writes an entry into the open changeset again, the changeset's state is compared with what sync last wrote there:
  a reviewer's entry or further edit is a conflict and stays, unless `--theirs`. Once recorded, a non-live entry keeps
  that state while the changeset waits. A stored item is read under the current model (`SyncItems.ContentHash`) so a
  model change while waiting isn't a false conflict. `PendingBaseAsync` gives a created page its parent, gives no
  placement to a page not live in any language, and `Steps` keeps that page's place; an existing page live again gets
  the source's place from its drafted place too. A create without a language must be in `ctx.CreatedWithoutLanguage`, or
  `CreateEntryHandler` drafts the default one. End times are carried for unpublished languages too (`TimeChanges`
  covers `VariantPublishUntil` keys), only when any part of the entry is live after the publish
  (`ChangesetPublishing.Plan`), and skipped when the target has no such variant until the source publishes it. Pending
  bases hold only the state the hash compares (no blob metadata or signed access) and go when the changeset is
  abandoned. A delete of a page with no stored placement ignores a move recorded with it, so `PendingBaseAsync`
  corrects its parent to the stored drafted place.
