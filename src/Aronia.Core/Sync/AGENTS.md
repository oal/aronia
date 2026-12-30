# Environment sync

- Environment sync (M10-B, `src/Aronia.Core/Sync`): `SyncApplier` applies pages as plans through `PlanExecutor`, after
  locking every entry the steps touch and before anything is written (blob rows for fall-through included; read blobs
  with `GetBlobAsync`, not the key-share-locking `GetBlobsAsync`, before those locks). Publishing a sync changeset is a
  separate step at the start of a call (`FinishAsync`), so the publishing pipeline takes its locks first. Tests run two
  hosts (`SyncTests`: the source with `listen: true`, the target configured with its URL and a `content:read` token);
  the source's feed trails its commits, so wait on `sync.changes` after the target's cursor before pulling. Since
  M10-B2: before the plan, the applier restores deleted entries in the changeset (`EntryLoader` lets a layer that
  records an entry's restore draft it), forks parts unpublished here into it (`changesets.addEntry` from shared) and
  removes the changeset's drafts of parts coming down; anything it writes before `PlanExecutor.ApplyAsync` comes after
  `PlanExecutor.LockAsync`, and a settlement of a changeset a person published (`SettleAsync`) is written after the
  page's locks too. `sync.fetchFiles` (`aronia sync files`, #196) fetches every blob that still falls through (`metadata.fallthrough`)
  and that its asset uses, a page a call: `FetchSyncFilesPreparer` reads the rows and fetches before the executor opens the
  transaction (`IOperationPreparer`, `OperationContext.Prepared`: slow work that writes no storage, once per call), and the handler
  only writes (touch, `removed_files` for a blob collected meanwhile, removing the metadata). A restricted asset's file is fetched
  with the `access` the source's `sync.changes` signs for the source's `Token` (`SyncBlob.Access`).
  `FinishAsync` validates an open changeset first and removes the entries publishing's problems name
  (`ProblemException.Entry`, set by `Publisher.ValidateAsync` and `Routing.PlanAsync`), then publishes on the next
  step. `sync.readPersonalData` is an explicit permission (`Permissions.Explicit`: `*` doesn't stand for it; the local
  developer holds it); a test source that should send personal data runs in development or grants it in a role.
  M10-C1: a sync changeset that goes to review (or is found waiting) records the base each entry will have once it
  publishes, hash and state (`sync_pending_bases`, built from `Publisher.Prepare`); once recorded, a non-live entry
  keeps that state while the changeset waits. Settling one a person published takes those as the bases, never the
  entries' state when the next sync runs (an edit made after that publish must stay a conflict). A delete of a
  page with no stored placement ignores a move recorded with it, so `PendingBaseAsync` corrects its parent to the stored
  drafted place.
