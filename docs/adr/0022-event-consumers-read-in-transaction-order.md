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
- The preview stream isn't such a consumer: it needs to know only whether anything new has committed, and at once, while the horizon
  waits for the longest transaction in the cluster. Its cursor is the snapshot of its last read, and new is what that snapshot
  couldn't see: a transaction id from its `xmax` on, or one among those it lists as running
  ([07](../spec/07-frontend.md#a-change-the-stream-missed)). It gives no order, and may list only the oldest of many running transactions, so it doesn't replace the pair above.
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
- The ids are the server's: a database restored on another one brings ids that server hasn't given out ([Another server's ids](#another-servers-ids-413)).

## Lock order

Every transaction takes its locks in one order, so two can't each hold what the other waits for:

1. The user's access lock (advisory, `user:{id}`): shared by every write a user makes through the executor and by each
   chunk of their runs, exclusive for whatever changes what they may do: `users.setRoles`, `users.invite` with roles,
   `users.disable`, `users.delete`, a provider's sign-in that changes their mapped roles, and a recovery that replaces their
   ways in. A write reads its rights once it has the lock, so a change waits for the writes that go by the old rights, and those
   after it go by the new: nobody writes back a role that was just taken from them. An operation names the user whose
   access it changes (`IChangesAccess`), and the executor takes that lock and the actor's own together, before it reads anything, in id
   order, and once, exclusive, when the two are one user. So two administrators who change each other take turns, and the second goes
   by the rights the first left. A handler never takes it: it would then hold its actor's and wait for the other.
   A holder of one can still queue for another's behind someone who waits for it exclusively, whose turn waits for a publish that counts
   the first one's approval: only the queue's order closes that cycle, which Postgres' deadlock check resolves by changing the order.
   Removing a site takes its limited grants without these locks, since a schema plan holds the publish lock by then, which
   a user's write may be waiting for: a limited grant gives no permission of the platform, so its holder can't write it back, and
   the plan holds the site's entries. Someone else can: an administrator who gives such a grant while the site is removed. So `users.setRoles` and
   `users.invite` with a grant limited to a site take the token lock (step 3), which the removal holds from before it deletes the site's grants, before
   they look whether the site (and a subtree's page) is still there and write: a grant that came first is deleted with the others, and one that comes second is refused. Revoking a token, a connection or a client takes none either: what a token was given
   never changes, and tokens are made and revoked under the token lock (step 3). Re-checking another stored actor (the
   scheduler of a due changeset, an approver when a publish counts their approval) takes that user's lock shared later,
   after the publish lock: nothing holding a user's lock exclusively ever waits for the publish lock, changeset or
   entry locks, so this can't close a cycle.
   Then a sync source's lock (advisory, `aronia.sync:{name}`, M10-B): `sync.pull` and `sync.push` take their
   source's first; a pull reads the source over HTTP before its transaction, holding nothing, and checks under the lock that its
   cursor is still the one it read from. `system.reset`'s real call (not its dry run, nor
   a call that stops for its confirm token) takes every source's, configured or stored, in name order, then its table
   locks (`entries` and `events`, ACCESS EXCLUSIVE, which its `TRUNCATE` takes anyway) before any write: so a pull that is
   writing commits first and the reset then clears what it wrote, or waits and reads the source from the start. No
   transaction waiting for the reset's tables holds a sync source's lock (a sync holding one makes the reset wait before
   it takes them), and the reset takes no advisory lock after them.
   Then the lock of an actor's runs (advisory, `runs:{actor}`): `plans.apply` and `migrations.run` take it where they start or resume a
   run, before they count the actor's unfinished ones and before any write, and hold it until the run is stored. Nothing that holds it takes a sync source's.
2. The publish lock (advisory), then the changeset lock (advisory; shared for a write into it, exclusive to publish,
   schedule or review it), then entry locks in id order (advisory, before the first write), and after them, in the same
   statement, a share of the **covering lock** (advisory, `entries`), which it only tries for. A plan naming a changeset
   that already exists takes its lock exclusively before any entry or placement lock, whether or not it publishes
   (`PlanExecutor.ApplyAsync`), and a run's chunk does the same (`ApplyStepsAsync`); so no other
   write into the changeset holds an entry, placement or layer lock in it, and its state is checked under the lock. (A move in
   the shared draft, a direct publish and a schema plan can take its layer's lock without it; they come before or after the plan's.)
   A plan with a new changeset needs no lock on it, since no other transaction sees it. A plan that names a changeset and replaces the
   untouched changeset of a failed or cancelled run (`FailedRunChangesets`) locks its named changeset and those candidates together,
   exclusively, in id order, after the publish lock (when it publishes) and before any entry locks, so two plans locking the same
   changesets can't deadlock; it locks all their entries together with its own in one call. A run's worker locks the changeset rows
   it replaces in id order before its first chunk, and locks their entries in one call. A transaction over very many entries takes the covering
   lock exclusively instead of a lock per entry ([below](#many-entries-179)). Whatever publishes takes the publish lock before its
   entries, a plan with `publish: true` included; the Postgres store refuses the publish lock after entry locks. A due
   moment takes the publish lock, then a due changeset's lock, then the entries it changes together with the due
   takedowns it takes in one `LockEntriesAsync`; one transaction takes down at most 500 entries.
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
   so the order above is unchanged. `changesets.removeEntry` of a tree page the changeset created takes the placement lock
   under that page in the changeset (after its entry lock, before it reads what is under it, #204), so a create under
   it can't land between its check and its purge. A create with a parent takes that lock before it reads the parent, so
   one that waited finds it gone (not found); a recorded move under a page a changeset created is refused anyway
   (`notAllowedChild`, from its own check after the lock), except environment sync's, which takes the placement lock
   under that page first. Sync's set-aside, which removes several in one transaction, takes them all up
   front after its entry locks. With `move` it also writes the shared draft, so it takes the publish lock before the changeset's,
   then the entry's lock with those of the pages drafted under it in one call, then the placement lock of its new place there.
   Then the draft-routes locks (advisory, #185), for derived routes ([03](../spec/03-content-model.md#routes)): they are made of
   a layer's routes and the published ones together, and a write into a changeset and a publish change the two at once without an
   entry in common. There is a global lock (`draftRoutes`) and one per layer (`draftRoutes:{layer}`); every holder takes the
   global side first, shared or exclusive, then the layer's, so the two orders never cross. Projecting the drafts of published
   pages or of a mount's settings (a publish that changes what other drafts derive, a discard, a move, a schema apply) takes
   the global lock exclusive. A write whose documents and routes derive from routes (a tree page, a page routed by a reference
   prefix or a mount, a reference prefix source, or mount settings, including a page's first path) takes the global shared
   side and, before reading, the shared side of the layer it projects into: a publish that changes only fields others don't
   derive from (a heading, say) reprojects a drafted page into its layers without the global exclusive lock, and a path
   change in any of those layers (a rename or move, first or not) must take turns with that projection rather than fall on
   either side of it. The layers' locks are taken in one statement with the global one, in layer id order, since a
   publish or a plan projects many entries into the same few layers; no lock is per entry. Above a quarter of the server's
   lock table in all, a transaction takes the global lock exclusively instead of any layer lock, so a page drafted in very
   many changesets doesn't run out of locks; this is decided before any layer lock is taken. A write that moves pages in a
   layer (a slug or route field, a place, a tree page's path, a mount, or a reference prefix), drafts or stops drafting mount
   settings, adds a locale to a tree page, or removes a layer's own routes (undoing a draft, an abandon, the end of its
   publish) takes that layer's exclusive lock too: before reading, from the entry's own rows in the layer (its draft's last
   segment differs from its current slug, it has routes derived from it or a route derived for it, any unpublished locale
   has no own route there yet, or its first path is in a layer with a mount of its own) and from what its drafts show (a
   route field, a move, a mount or prefix source draft, a new locale, or no drafts left); the query that reads the rows
   includes the routes derived for the page, not only its own. The
   read is one query; a tree page's slug is changed only by its own writers, which hold its entry lock, so reading that
   before the lock is safe. Ordinary draft writes, creates, publications and renames therefore never hold a layer's shared
   lock and then ask for it exclusively. A move of an unpublished page to another parent in the shared draft takes every
   layer that drafts the page exclusively before it projects it, since the page's path changes in each of them. A move
   recorded in a changeset under another parent takes its layer's before its cycle check, which reads
   the changeset's own moves (#211): two moves into one changeset that would put two pages under each other take turns, and the
   second sees the first (the move's projection takes the same lock anyway). A plan with a new changeset can still take
   its own new layer shared and later exclusive, which no other transaction can see. A draft write that derives nothing takes neither.
   They are taken after the transaction's first write, so the waiter's transaction id may be older than the holder's. That
   orders nothing a consumer relies on: the two write no entry in common, and the locks guard derived rows only, which no event
   describes. What a projection derives from routes is read after taking them, and they are held to the commit, so whoever comes second reads what
   the first committed. A publish takes the global lock exclusive when what it publishes can change other entries' drafted
   documents or routes (a tree page's path, place or effective visibility, going live or coming down, a moved anchor, or a
   changed reference prefix or mount), done after its published writes and before it reads the drafted pages it projects again:
   a writer that came first committed its draft, which the publish reads and projects again under the lock; one that comes
   second waits and then derives from the new published state. A plan publishing in the steps' transaction (`ctx.EntriesLocked`)
   projects those late drafted pages without entry-locking them, under this lock. Projecting drafts again can also drop a page's
   own draft in a layer (its drafts were published or spent), and the pages that layer derives routes for then follow the
   nearest page above them it drafts again; so publishing takes the exclusive lock of each layer whose draft it drops
   (`draftRoutes:{layer}`, in layer order) before writing any draft document. A publish that changes only fields others don't
   derive from (a heading, say) takes no global exclusive lock, but takes the shared side of the lock of each layer whose
   drafted page it projects again, before it reads those routes, so it waits for a plan or other operation that holds one of
   those layers exclusively, just as it waits for a rename there; a heading publish that spends a shared draft takes the
   shared layer's exclusive lock, as a rename there does. The shared sides can't
   close a cycle with the locks above, which are all taken before the first write, nor with draft documents and routes, which
   are written only after them. The covering lock (#179) is one of those: shares are
   only tried for (or, in a turn, waited for before the first write), and it is asked for exclusively only with entry locks, before
   the first write, so a holder of the draft-routes locks never waits for it. Ordinary writes decide their layer lock before
   taking it and never upgrade; a transaction that writes drafts and then needs a lock it didn't take (a plan whose steps
   first take a layer shared and then change a path in it, or need the global lock after a step held it shared, or
   `changesets.addEntry` with a discard) can deadlock with another such transaction, and is retried; four deadlocks in one
   call answer 500.
3. Row locks of identity rows, in the order users → (the role managers' lock) → the token lock (advisory, per schema)
   → connections (`authorizations`) and their grants (`oauth_grants`) → sessions and tokens. Between the user's row and the connections sits the role managers' lock (advisory, exclusive,
   `roleManagers`, M15-B2): `users.setRoles`, `users.disable` and `users.delete` take it after the target user's row
   lock, only when the change takes `roles.manage` from a user who counts as able to give roles back, and then count
   who else can. `users.delete` first locks the rows of the users the target invited (`invited_by`, which the deletion
   rewrites; M15-B3), in id order, so nothing waits for a user's row or access lock while holding the role managers'
   lock. What a holder of it writes after it (the target's grants, connections, tokens and sessions; a deletion's
   rewrites of rows elsewhere that name the target) is never held by a transaction waiting for it: the three take it
   before their first write to such rows, and other writers of them don't take it. So it can't close a cycle. The authorization server takes the user's shared access lock (`LockUserAccessAsync(false)`) and locks the user's row (`FOR KEY SHARE`) before it claims a code, refresh token or
   device code or answers a consent page (it learns the user from the connection first, with a plain read), as
   `users.delete`, `users.disable` and a replacing recovery take the access lock exclusively and lock the row (`FOR UPDATE`) before revoking the user's connections and grants.
   (The access lock keeps a stream of token requests from starving a deletion's row lock: new requests queue behind the
   exclusive one, while the token lock below still serializes what is actually issued or revoked.)
   Token creation and every token revocation (`tokens.revoke`, a connection's or client's revoke, sign-out, disabling
   or deleting a user, site removal, adopting a copy), and storing a grant limited to a site, take a single transaction-scoped exclusive advisory lock per
   schema (`aronia:{schema}:tokens`, `IOperationStore.LockTokensAsync`; SQLite's single writer is the same lock) after
   the user's row lock (and any publish/entry locks, and the changeset lock `preview.createToken` takes shared for a version
   overlay's changeset) and before any connection, grant, session or token row lock. The
   lock is taken in a statement of its own before the statement that reads the creator or snapshots the revocation: a
   revoke that comes second starts its update on a snapshot that includes the new token and revokes it, while a
   creation that comes second re-reads its creator and refuses it when revoked or expired. Creation then locks the
   creator token row `FOR SHARE`. The token endpoint's issue paths (session token, code/refresh/device exchange,
   client credentials) take the same lock before claiming a grant, rotating/locking a client or inserting a token;
   `clients.rotateSecret` and `clients.delete` take it before changing the client row; schema actions that write
   tokens (renaming a visibility group, removing a site) take it after the publish and entry locks before their writes.

   A comment's locks ([15](../spec/15-comments.md#locks)) come after the changeset's and the entries'.

   Queued account emails (`recovery_requests`) follow the user's row: `users.recovery` reads the oldest without locking it,
   locks its user's row, then claims the row by id, and user operations lock the user's row before deleting their queued
   emails (`users.invite`, `users.recover`, `users.disable`, `users.revokeInvitation`, `users.delete`). Invitation and
   recovery links (`user_links`) follow it the same way: completing one locks the user's row, then claims the link.

   The per-flow throttles (`HitThrottleAsync`) count under a transaction-scoped advisory lock of their key
   (`aronia:{schema}:throttle:{key}`), and a client's registration takes one per schema (`aronia:{schema}:registrations`) before
   it counts the unused ones; both in a statement of their own, so the count after it sees what the holder before stored
   (SQLite's single writer is the same lock). They come after the user's row where a user operation
   takes both (`users.invite`, `users.recover`) and first everywhere else, and a password attempt's is committed before the hashing
   starts, which holds nothing: the user's row is locked after it, and what the password is worth is decided there.
4. Changeset rows, last, in id order: a side effect that drops an approval (`ChangesetReviews.FlushWritesAsync`, after a
   publish, a rebase, a schema action or a shared-state write) and a revoke that leaves an approved changeset without an
   approval (`ChangesetReviews.VoidRevokedAsync`) read the row `FOR NO KEY UPDATE` after every lock above
   (not `FOR UPDATE`, which waits for the key share a draft written into the changeset holds on it, whose writer may be waiting for
   the draft-routes lock). FlushWrites checks only approved changesets holding an affected entry or its tree descendant,
   so it takes no lock on unrelated changesets, and the affected-changeset lookup is skipped when no changeset is
   approved. Any operation that changes shared publishing state (including a create, duplicate or re-key of a tree page
   in the shared draft) takes the publish lock before its entry and placement locks, so it waits behind an in-progress
   publish as a move does, and a publish holding a changeset row and waiting for an entry can't deadlock with that
   writer waiting for the changeset row. A review's decision (`changesets.approve`, `changesets.reject`) keeps checkpoints and then
   writes the row, so it locks all of the changeset's entries in one call right after the changeset's lock, before it writes anything. A transaction that holds a
   user's access lock exclusively (`users.delete`, `users.disable`, a replacing recovery) never takes one: it voids the approvals (a column of
   `changeset_reviews`) and leaves the changeset's state to the next sweep, since a publish holding the changeset may be
   waiting for that user's lock to count their approval.

   At commit, before the find-keys lock, a transaction acting as a stored actor looks again at the token rows it relies on
   (`IOperationStore.RelyOnTokenAsync`; `FOR SHARE NOWAIT`). It takes token rows after changeset rows, against the order above, but
   never waits for one: a row someone else has, most likely to revoke it, or one revoked since, ends the transaction as a
   serialization failure, and it runs again from the start, where the check refuses a revoked token. Locking the row when it is
   first read instead would give the transaction its id before its entry locks, and make a revoke wait for a whole publish. On
   SQLite the transaction starts over when a token was revoked between its first read and its first write; after that it
   is the only writer.

5. The find-keys lock (advisory, M11-A2; placed here in M11-C2), last of all, at commit: shared for a writer's refresh
   of its own entries' `entry_find_keys`, exclusive for a schema apply's refresh of a site's entries or a tree type's
   (which covers entries it holds no lock on). Its holder takes no other lock after it, so it can't close a cycle; a
   site refresh taken earlier, while the schema apply could still take changeset rows, could wait for a writer that
   held the lock shared and waited for one of them. (`entries.find` refreshes the keys of what its transaction wrote
   before reading; a read writes nothing, so it takes no lock.)

6. Edit lease rows (`draft_leases`): `drafts.lease` and `drafts.releaseLease` take an advisory lock on the entry and layer,
   since leases with different keys can exclude each other, then its rows. Both come after the user's access lock and,
   for an agent's default layer, its changeset's lock, and nothing comes after them but the key share a new row's
   foreign keys take on its entry and changeset, the takeover's event and the presence notification. Writes read leases
   without locking them, `retention.expired` deletes lapsed rows on their own, and an entry purge reaches them only
   through the cascade, after its entry lock. A take whose entry was purged meanwhile (the foreign key fails) answers
   `not_found`, never a 500. Presence rows of an agent's write come after its events, in entry id order.

7. Blob rows, then their cached transforms' rows, then `removed_files` ([10](../spec/10-platform.md#removing-files)). A write that references a blob locks its row
   (`FOR KEY SHARE`) after its entry locks; an upload of bytes that are there updates it, which the first doesn't wait for. `blobs.collect` takes one blob
   at a time (`FOR UPDATE`), its transforms after it, and no lock above; `transforms.cleanup` takes transforms only, skipping those someone holds.
   No lock is held while a job calls the blob store.

A deadlock or serialization failure is still possible between unrelated orders the database chooses (two writers
upgrading the same changeset lock, say): the executor retries the operation, and the authorization server retries a
token request or a consent decision once and then answers with an OAuth error (`temporarily_unavailable`), never a 500.

## Waiting (#730)

A wait for one of these locks ends. Left alone, Npgsql's command timeout (30 seconds) ended it, and the host answered
`unavailable`/`databaseUnavailable` although the database was answering.

- **Postgres.** The statement that takes an advisory lock sets `lock_timeout` and puts it back, so it costs no round trip and never
  bounds a row lock or a schema change that waits on purpose (the schema lock, the sort keys' and the migrator's). The time is
  `Aronia:Storage:EntriesWait`, held under nine tenths of the command timeout: 27 seconds by default. A shorter `lock_timeout` of the
  database or its role stands. The bound is on each lock. A statement that waits for several holders one after the other can outlast
  the command timeout itself: if the server then answers Npgsql's cancel, the wait is busy too, and a connection it doesn't answer on
  is the database not answering.
- **The answer** is `unavailable`/`changesetBusy` for a changeset's lock (and an agent's changeset's), and
  `unavailable`/`writeBusy` for every other, its detail naming what was held, both with `Retry-After`. The operation is not run
  again, which would only wait again. A `lock_timeout` of the database or its role that ends a row lock's wait is `writeBusy` too (it
  was run again as for a deadlock, four times, and then answered 500). `FOR SHARE NOWAIT` on a token being revoked is still run again.
- **SQLite** has one right to write and can't say what its holder is doing, so an operation that waits longer than
  `Aronia:Storage:EntriesWait` for it answers `writeBusy`. A background loop's session waits as long as it takes, as before.
- **Loops** try again: a due changeset stays scheduled, a plan's run waits, the authorization server answers
  `temporarily_unavailable` and the other loops take their next tick. A job's operation is tried again until the job's timeout, and
  an event handler that meets it keeps its event with no attempt counted
  ([10](../spec/10-platform.md#event-handlers)). `entriesBusy` ([below](#many-entries-179)) is a wait like these two for all of
  them.
- **Startup** runs the schema apply again for as long as another operation holds what it needs
  ([02](../spec/02-architecture.md#waiting-at-startup)): each attempt is an operation that rolled back whole, so it waits under the
  command timeout as any write does, and a database that doesn't answer still stops the host. Between two attempts it gives up its
  place in the lock's queue.
- **What has acted outside Aronia** never answers as a wait, `entriesBusy` included: it is `conflict`/`concurrentChange`, with no
  `Retry-After`, as for any other failure after acting.
- **Idempotency keys** have no lock of their own. A second call with the same key waits for the first where it writes (an entry's
  or a changeset's lock), and then replays it.

## Many entries (#179)

Postgres keeps every advisory lock in one table in shared memory, whose size follows `max_locks_per_transaction` ×
(`max_connections` + `max_prepared_transactions`): 6,400 locks with the default settings, and in practice 14,000 to 16,000 before
it answers `out of shared memory`. A lock per entry runs out there. A schema plan that recomputes the routes of 40,000 pages did.

So there is one more lock, which covers every entry. Whoever locks entries takes a share of it, and a transaction that comes to
more entries than a quarter of that size (1,600 with the default settings, counted over the whole transaction, not per call)
takes it exclusively and no more entry locks. It then holds every entry: it waited for each writer that had its share, and
no later one gets a share until it is done. A quarter, because the table is the server's, not the transaction's: several such
transactions at once, and everyone else's locks, still fit. Raising `max_locks_per_transaction` raises the number, and lets
larger operations run beside the writers of other entries.

- **Writers try for their share, then wait for it in turn.** While a transaction holds the covering lock exclusively, or waits for it, a
  writer that finds no share gives up its transaction at once, and the executor waits, without a connection, for a turn: there are a third
  of the process's connections for operations, given out in the order they were asked for. In its turn the operation runs again, and its
  first entry locks are one statement: it waits in Postgres' queue for its share, for up to two seconds (`lock_timeout`, set within that
  statement only), then for its entries, each for at most `deadlock_timeout` / (2 × entries) (below), and gives the turn back. It holds no
  entry's lock while it waits for its share, so writers of the same entries don't wait behind it. If either wait runs out, it gives the
  transaction up and waits for another turn, at the back. Postgres' queue keeps writers in order: when a large operation ends, those queued
  before the next one get in before it, and writers of the same entry then take it one after another, since they wait for it instead of
  only trying (when they only tried, one got it and the others went to the back, behind the next large operation, and so on). Polling alone wouldn't: a
  retry got in only if it landed in the gap between two large operations, which is milliseconds when they follow each other. Waiting on
  connections alone would leave reads that need one (files, tokens not yet cached, the admin's reads) none, once more writers wait than the
  pool has connections for operations. An operation gives up after `Aronia:Storage:EntriesWait` (30 seconds) in all, its waits for a turn
  included, and answers `unavailable`/`entriesBusy` with `Retry-After`; a plan's run waits as long as it takes (its worker keeps the lease),
  and the scheduled publisher leaves its changeset for the next tick. What an operation took before its entries it holds while it waits in
  Postgres' queue: its user's access lock (shared), a changeset's, and for a publish the publish lock, so other publishes can wait behind
  it, on their connections, for up to those two seconds.
- **The order within the statement is entry locks, then the covering lock.** A publish locks its page, then perhaps its
  thousands of descendants. A writer waiting for that page must not hold a share meanwhile, or the two wait for each other. So the
  writers of the entries the transaction locked one by one before it took the covering lock do wait for it, on their connections, as
  before this. That can be all of its entries: a changeset publish of up to 1,600 entries that locking its pages' subtrees tips over the
  number holds every entry of the changeset one by one. When that transaction ends, Postgres releases its locks some at a time, so such a
  writer can have its entry a moment before the covering lock is free: it then finds no share and runs again in its turn, like any other.
  A writer in its turn has its share first, so it waits for the entries of that statement for less than half of `deadlock_timeout` in all, and gives up after that.
- **Deadlocks.** A writer that holds a share waits for nothing that comes after it but the publish lock, and only if it took that lock
  out of order, or the draft-routes lock, whose holders don't wait for the covering lock. Whatever publishes takes the publish lock first, plans with `publish: true` too (they took it only in their last step,
  so a small plan holding its share waited for it while a large publish holding it waited for the covering lock). The store refuses
  the publish lock after entry locks, so a new path can't bring that back. A transaction that takes the covering lock at once waits
  only for holders of shares, which then wait for nothing it holds. One that locked a few entries first (a page, then its descendants)
  can have an entry a writer with a share asks for in a later statement of its own. Postgres finds that after `deadlock_timeout`
  (a second) and the executor runs the loser again, as for the deadlocks named at the end of the lock order. Two transactions that both
  hold a share and both want the lock exclusively would deadlock too: publishes can't, since they hold the publish lock, and the others
  (a review, an abandon, a plan of drafts) ask for all their entries in one statement. A writer in its turn holds no entry's lock while it
  waits for its share. With its share it can wait for an entry whose holder then waits for the covering lock exclusively. That holder
  began to wait after the writer had its share (before it, the share would have queued behind it) and so after the writer's statement
  began, and it looks for a deadlock `deadlock_timeout` later. The writer's waits for its entries in the same statement, with no round trip
  between, end within half of that, whatever the network and the setting, so it gives up first and the holder goes on. A writer in its turn
  with more than 64 entries (a large operation that found no share) still only tries for them. Any other wait that runs out is
  [bounded](#waiting-730) and answered `changesetBusy` or `writeBusy`.
- **Event order holds.** The covering lock is advisory and comes before the first write, as the entry locks do, so it assigns no
  transaction id. Once a transaction holds it exclusively, no entry lock it asks for can wait, so one asked for after its first
  write is fine.
- **An ordinary write pays no round trip**, only one more lock in the same statement. From the moment a transaction wants the lock
  exclusively until it ends, every write that locks an existing entry (a save, a publish, a move, a write into a changeset; their dry runs
  too) waits for it instead of only those of the entries it touches. Creating an entry locks no existing one, and reads take no such lock.
  Before this, an operation between 1,600 and about 14,000 entries kept only the writers of its own entries waiting; now it keeps all of them.
  A changeset of 2,000 pages publishes in about 2.6 seconds on Postgres' default settings; four editors of other pages saved about 1,900
  times in as long without it, and 31 times beside it, the longest waiting 2.6 seconds.
- **Other locks stay few.** Changeset and user locks are a handful per transaction, placement locks one per parent a chunk of a plan
  (500 steps) places pages under, and row locks aren't in the table.
- **A full table is a typed problem** all the same (`unavailable`/`lockTableFull`, naming the setting), since other databases and
  applications share the server's table.

**Beside an older version.** A version of Aronia from before this takes no share, so it doesn't see an exclusive covering lock, and while both
run (a rolling deploy) one of its draft saves can land in the middle of any operation over the number above: a schema plan, the publish of a
large changeset, a move of a large section. The save, or what the operation did to that draft, can be lost. Publishes can't, since both
versions take the publish lock. Nor can anything up to the number above, for which both versions take a lock per entry; and over about
14,000 entries the older version failed outright. Nothing the new version does can close the rest: the older one has read the entry before
it writes anything that could be refused. So the rule is the operator's: on a site this large, run no such operation until every host runs
the new version, and deploy a model change that rewrites so many entries only after that
([02](../spec/02-architecture.md#very-many-entries-at-once)).

Considered instead:

- **Say to raise `max_locks_per_transaction`.** It needs a restart of a server the operator may not control, and every site finds the limit by
  hitting it.
- **Split the operation over transactions.** A plan's routes are one publish (paths trade places, and are checked against each other), so a half-applied one
  would be live.
- **One lock per bucket of entries** (by a hash of the id). Bulk operations would take every bucket, and writers of unrelated
  entries would wait for each other always, not only beside a bulk operation.
- **Lock the entries' rows.** Rows need no room in shared memory, but a row lock assigns a transaction id, which event order can't have.
- **Writers that wait for their share**, on their connections, as the first version of this did. It is fair, since Postgres grants the
  queue in order, but reads that need a connection for operations then waited as long, and answered 503 once the pool's wait ran out.
- **Writers that only try for it**, as the second did. Reads were fine, but a writer lost its place each time it gave up: behind large
  operations that followed each other it waited for all of them (twelve publishes of 130 entries from two publishers: two saves of
  another page got through, one after 1.7 seconds, the whole sequence; with a third of the connections queueing, thirteen, none longer
  than 0.12 seconds).
- **Writers that queue holding their entries**, after the statement that took them, as the third did, while a slot was free and polling
  otherwise. Others of the same entries waited behind them on connections, with no bound: 24 saves of three pages kept a file's read
  waiting 7 seconds, a token's 13 and the admin's 19 (now 15, 52 and 59 ms). And slots went to whoever retried first, so writers beyond
  them still waited for a whole sequence: twelve editors of different pages beside 48 publishes of 280 entries, the longest save 14.5
  seconds of 14.5, one editor three saves (now 0.31 seconds, the fewest 72).
- **Writers in their turn that only try for their entries**, as the fourth did. Writers of the same entry all had their shares when a
  publish ended, one got the entry, and the others went to the back, behind the next publish: twelve editors of one page beside those 48
  publishes, the longest save 13.9 seconds of 13.9, one editor one save; four editors 6.3 seconds (now 0.67 and 0.32 seconds, the fewest 25
  and 48).

## Another server's ids (#413)

`pg_dump` and logical replication copy `events.tx_id` and the consumers' cursors, and the server they arrive on counts from its own number (a
new one from about 750). Restored events with higher ids were then above every reader's horizon, and new events sorted before the
restored cursors, so nothing was delivered until the new server had counted past the old one. `pg_upgrade` and copies of the
data folder take the counter along and need nothing.

At startup, after the migrations and under their lock, a CMS host looks for an event or a cursor with an id at or past
`pg_snapshot_xmax(pg_current_snapshot())`. No visible row has one on the server that wrote it. If there is one, a single statement
(`MovedEventLog`) numbers again every event up to the last position that has such an id, the cursors, and the handlers'
failures. **An event's new id is the number of distinct cursors before it**, and a cursor moves to the end of the events it had passed. So:

- no event changes sides of any cursor: nothing is skipped and nothing is delivered twice (except that when the new server had already counted into the restored ids, the last
  few restored events can keep theirs and come again);
- the events between two cursors share an id and follow their positions, which is the order an entry's events were written in
  (unrelated transactions may swap, as they may anyway);
- the new ids are below those of any transaction that writes an event (making a server takes some hundreds), so new events follow.

What was written on the new server before a host with this ran is after the restored positions (the sequence is in a dump; with logical
replication, which leaves it out, the operator sets it) and keeps its ids. It is read after what was restored. A consumer that had read some of it already gets that again.

No older host may be running meanwhile: a batch it had open would move its cursor by the ids from before.

If the new server's counter is already past every restored id, the order holds as it is and nothing is changed.

A cursor kept outside the database (a feed reader's, a sync target's) can't be renumbered. `KnowsAsync` refuses it (`badCursor`)
instead of answering that nothing is new: its id is ahead of the server's, or isn't the one its event has now. If the event has been
pruned, a restored event as the last one before it is enough to refuse. A reader that starts over needlessly loses only time.

Considered:

- **An offset per database**, added to the server's ids: it rewrites nothing and keeps outside cursors valid, but needs a system migration, and
  every comparison with a snapshot (the preview stream's too) would have to know it.
- **The order kept exactly**, an id per restored transaction: a new server has fewer free ids below its own than a log has transactions.
- **The cursors moved to the end of the log**: drops what was waiting, and still leaves the restored events above the horizon.

The statement writes every restored event once: 500 000 took 6 seconds and doubled the table's size on disk until autovacuum reuses the
space. SQLite has no transaction ids: its log is in order of position, and a copied file goes on as it was.
