# Event consumers read in transaction order, below the in-flight horizon

Event positions come from an identity column, so they are taken when an event is inserted, not when its transaction
commits. A transaction that writes early and commits late leaves a gap that a later-committing neighbour fills
first. A consumer that kept a position cursor would read the neighbour, move past the gap, and never see the late
event. Aronia's consumers read only events whose writing transaction (`tx_id`, `pg_current_xact_id()`) is below
`pg_snapshot_xmin(pg_current_snapshot())`, ordered by (`tx_id`, `position`), and their cursor is that pair. Every
transaction below the horizon has finished, and any transaction still running has an id at or above it, so its
events sort after everything already read. Nothing is skipped, whatever order transactions write and commit in.

## Considered options

- **Position cursor with gap detection and timeouts** (wait for a gap to fill, give up after a while): keeps commit
  order, but a timeout either skips a slow transaction's events or stalls everyone, and the right timeout depends on
  the longest transaction.
- **Position cursor below the horizon** (read positions only while no older transaction is in flight): still skips
  an event whose transaction took its id late but its position early.
- **Transaction order below the horizon** (chosen): never skips, needs no timeout, and costs one index on
  (`tx_id`, `position`).

## Consequences

- Events are delivered in transaction order, which can differ from commit order between unrelated transactions.
- **Events of one entry keep its write order** only if a transaction gets its id after every earlier writer of the
  entry has finished. A transaction gets its id at its first write, and a row lock (`SELECT … FOR UPDATE` or
  `FOR SHARE`) counts as a write. So the entry and changeset locks are transaction-scoped advisory locks, which assign
  no id, and every writer takes all of its entry locks before it writes anything. A transaction that waited for a
  writer of the entry then gets a larger id than that writer, and its events sort after the writer's. (The first
  version locked the changeset row `FOR UPDATE`: a changeset publish got its id there, then waited for an entry lock
  held by a later shared-draft write, and consumers read its `entry.draftRebased` before the `entry.draftSaved` it
  acted on.) The store refuses an entry lock taken after the transaction's first write, so a new code path can't
  break this silently. An agent's first write creates its per-client changeset, which is a write, so it locks the
  entry before creating the changeset.
- The horizon is cluster-wide: a long transaction in any database of the Postgres cluster delays every consumer
  (never skips). Large plans apply in chunks partly for this reason ([ADR 0020](0020-chunked-plan-application.md)).
- A consumer claims batches with a transaction-scoped advisory lock rather than a row lock, so an open batch takes no
  transaction id and doesn't hold the horizon back.
- The change feed and environment sync use the same cursor shape.

## Lock order (as built, M8-B2; changeset rows M9-B1; placement locks M14-A3; sync sources and the reset's tables, #27; the draft-routes lock, #185)

Every transaction takes its locks in one order, so two can't each hold what the other waits for:

1. The user's access lock (advisory, `user:{id}`): shared by every write a user makes through the executor and by each
   chunk of their runs, exclusive for `users.delete` and `users.disable`. Re-checking another stored actor (the
   scheduler of a due changeset, an approver when a publish counts their approval) takes that user's lock shared later,
   after the publish lock: nothing holding a user's lock exclusively ever waits for the publish lock, changeset or
   entry locks, so this can't close a cycle.
   Then a sync source's lock (advisory, `aronia.sync:{name}`, M10-B): `sync.pull` and `sync.push` take their
   source's first, and hold it while a pull reads the source over HTTP. `system.reset`'s real call (not its dry run, nor
   a call that stops for its confirm token) takes every source's, configured or stored, in name order, then its table
   locks (`entries` and `events`, ACCESS EXCLUSIVE, which its `TRUNCATE` takes anyway) before any write: so a pull in
   flight commits first and the reset then clears what it wrote, or waits and reads the source from the start. No
   transaction waiting for the reset's tables holds a sync source's lock (a sync holding one makes the reset wait before
   it takes them), and the reset takes no advisory lock after them.
2. The publish lock (advisory), then the changeset lock (advisory; shared for a write into it, exclusive to publish,
   schedule or review it), then entry locks in id order (advisory, before the first write).
   After the entry locks, and still before the first write, a write that chooses a tree page's sort key takes the
   placement lock (advisory, exclusive, M14-A3) of the parent's children in that site and layer (`place:{site}:{layer}:{parent}`,
   the layer a changeset or the shared draft): `entries.create`, `entries.move` (and its recorded form),
   `entries.duplicate` (through its create) and `entries.restore` hold it from reading the siblings' keys to writing
   their own, so two never choose one key. A move that re-keys siblings sharing its neighbour's key locks those
   siblings' entries right after it (before the first write; out of id order with the moved entry, so a deadlock with
   another writer is possible and retried). A plan's steps take it as each step places a page, after the steps before
   it wrote (`OperationContext.PlacesInSteps`; such a step re-keys nothing): its waiters order only sibling keys,
   which no consumer reads in event order. A changeset the operation created itself (an agent's first write) needs no
   placement lock: nobody else sees it. Publishing doesn't take it: the publish lock serializes it with moves and
   restores, and `SiblingPlacer` keeps placed keys apart; a placed key meeting an unplaced page's draft key is ordered
   placed first and re-keyed by the next move beside it. The rule: whoever chooses a sort key takes the placement lock
   under its parent first. Since M14-A4 an unplaced page's key lives in `draft_places` (05), written by those same
   writers under the same locks, and by publishing (which records the key a page already had, under the publish lock),
   so the order above is unchanged.
   Then the draft-routes lock (advisory, #185), for derived routes ([03](../spec/03-content-model.md#routes)): they are made of
   a layer's routes and the published ones together, and a write into a changeset and a publish change the two at once without an
   entry in common. Projecting the drafts of published pages (a publish, a discard, a move, a schema apply) takes it exclusive; a
   write that moves pages in a layer (a slug or a place there that differs from the published one, or stops doing so),
   or drafts a published entry others take a path prefix from, takes it shared, with its layer's own (`draftRoutes:{layer}`) exclusive. An ordinary draft write takes neither. It comes after the
   transaction's first write, since what it writes decides whether it needs it, so the waiter's transaction id may be older
   than the holder's. That orders nothing a consumer relies on: the two write no entry in common, and the lock guards derived
   rows only, which no event describes. Everything derived is read after taking it, and it is held to the commit, so whoever comes
   second reads what the first committed. It can't close a cycle with the locks above, which are all taken before the first
   write, nor with draft documents and routes, which are written only after it. A transaction that writes drafts and then
   needs it, or needs it exclusive after holding it shared (a plan's steps; `changesets.addEntry` with a discard), can deadlock with
   another one, and is retried.
3. Row locks of identity rows, in the order users → connections (`authorizations`) and their grants (`oauth_grants`)
   → tokens. Between the user's row and the connections sits the role managers' lock (advisory, exclusive,
   `roleManagers`, M15-B2): `users.setRoles`, `users.disable` and `users.delete` take it after the target user's row
   lock, only when the change takes `roles.manage` from a user who counts as able to give roles back, and then count
   who else can. `users.delete` first locks the rows of the users the target invited (`invited_by`, which the deletion
   rewrites; M15-B3), in id order, so nothing waits for a user's row or access lock while holding the role managers'
   lock. What a holder of it writes after it (the target's grants, connections, tokens and sessions; a deletion's
   rewrites of rows elsewhere that name the target) is never held by a transaction waiting for it: the three take it
   before their first write to such rows, and other writers of them don't take it. So it can't close a cycle. The authorization server locks the user's row (`FOR KEY SHARE`) before it claims a code, refresh token or
   device code or answers a consent page (it learns the user from the connection first, with a plain read), as
   `users.delete` and `users.disable` lock it (`FOR UPDATE`) before revoking the user's connections and grants.
4. Changeset rows, last, in id order: a side effect that drops an approval (`ChangesetReviews.FlushWritesAsync`, after a
   rebase or a schema rewrite) and a revoke that leaves an approved changeset without an approval
   (`ChangesetReviews.VoidRevokedAsync`) read the row `FOR NO KEY UPDATE` after every lock above
   (not `FOR UPDATE`, which waits for the key share a draft written into the changeset holds on it, whose writer may be waiting for
   the draft-routes lock). A transaction that holds a
   user's access lock exclusively (`users.delete`, `users.disable`) never takes one: it voids the approvals (a column of
   `changeset_reviews`) and leaves the changeset's state to the next sweep, since a publish holding the changeset may be
   waiting for that user's lock to count their approval.

5. The find-keys lock (advisory, M11-A2; placed here in M11-C2), last of all, at commit: shared for a writer's refresh
   of its own entries' `entry_find_keys`, exclusive for a schema apply's refresh of a site's entries or a tree type's
   (which covers entries it holds no lock on). Its holder takes no other lock after it, so it can't close a cycle; a
   site refresh taken earlier, while the schema apply could still take changeset rows, could wait for a writer that
   held the lock shared and waited for one of them. (`entries.find` refreshes the keys of what its transaction wrote
   before reading; a read writes nothing, so it takes no lock.)

6. Edit lease rows (`draft_leases`, M11-D; placed here in M12-A): `drafts.lease` and `drafts.releaseLease` lock the
   part's row (`FOR UPDATE`) after the user's access lock and, for an agent's default layer, its changeset's lock, and
   take nothing after it but the key share a new row's foreign keys take on its entry and changeset. Writes read leases
   without locking them, `retention.expired` deletes lapsed rows on their own, and an entry purge reaches them only
   through the cascade, after its entry lock. A take whose entry was purged meanwhile (the foreign key fails) answers
   `not_found`, never a 500.

7. Blob rows, then their cached transforms' rows, then `removed_files` ([10](../spec/10-platform.md#removing-files)). A write that references a blob locks its row
   (`FOR KEY SHARE`) after its entry locks; an upload of bytes that are there updates it, which the first doesn't wait for. `blobs.collect` takes one blob
   at a time (`FOR UPDATE`), its transforms after it, and no lock above; `transforms.cleanup` takes transforms only, skipping those someone holds.
   No lock is held while a job calls the blob store.

A deadlock or serialization failure is still possible between unrelated orders the database chooses (two writers
upgrading the same changeset lock, say): the executor retries the operation, and the authorization server retries a
token request or a consent decision once and then answers with an OAuth error (`temporarily_unavailable`), never a 500.
