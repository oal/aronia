# Entries, drafts and publishing

- Every change to published state goes through `Publisher` (prepare after-states, validate against a `FutureState`,
  check scheduled changesets with `ChangesetPublishing.GuardScheduledAsync`, write). Don't add a second publishing
  path. Since M10-D it is batched (the publish bar, [docs/perf/v1.md](../../../../docs/perf/v1.md)): plans load in bulk
  (`GetEntryInputsAsync`), validation prefetches routes, holders and anchors (`FutureState.PrefetchRoutesAsync`,
  `PrefetchHoldersAsync`), a check asked for each entry never goes through the values of every entry the state overlays (index them once in `FutureState`, dropped by `Apply`; `FutureStateCostTests`), and `WriteAsync` reads everything its writes need once (`GetPublishInputsAsync`, kept current
  by `PublishWrites`) and defers its writes (`IContentStore.DeferWrites`: statements whose result nothing reads go as
  one `NpgsqlBatch` before the session's next statement of any store, at `FlushWritesAsync`, or at commit). Keep reads
  out of the per-entry write loop: a read there flushes the batch and costs a round trip per entry (count statements
  with a throwaway counter in `PostgresStoreBase` and `QualityBarBenchmark` when in doubt). Store writes whose result
  isn't read use `WriteAsync`, everything else `CommandAsync`/`ExecuteAsync` (which send held-back writes first);
  draft documents are projected again once, after all writes (`DraftProjection.RefreshAsync(ctx, ids)`).
  `FutureState` is laid over by several changes in turn (scheduled changesets): what one of them moves without changing it is in the state for the next as
  a section (`FutureState.Sections`, looked up through `StoredPaths`), and pages planned before follow a later move (`Routing.FollowRoutesAsync`). Whether
  a change moves a page is asked of the state before it (`WasAtAsync`), never of what is stored alone. A new way a
  publish moves URLs must be in both. `ScheduledMoveTests` hold both orders, and `ScheduledMoveProperties` predicts every refusal.
- Publish until (03): a scheduled changeset due at or before a part's old end time that sets or clears it is the later will, so the part stays up until it publishes or fails (`DuePartsAsync`, for every takedown); an end-time change due after the old end does not bring it back. At a due moment the changeset's own plans are fixed, the largest set of due takedowns that validate with them is kept, and dropped parts are retried once what stays down is known.
- Publish checks (`IValidator<T>`, `cms.AddValidator<TEntry, TValidator>()`) run only from `Publisher.ValidateAsync`
  (`EntryValidators.Validate`), after the core's checks: per live language, or once with a null locale for a type
  without variants, from one DI scope, with the operation's token and retired fields stripped, at most 100 problems
  each. Don't call them from handlers or draft saves. A throw is an internal problem; a scheduled changeset retries it.
- Every draft write goes through `EntryWrites.SaveDraftAsync`, which first runs the autosave history
  (`Checkpoints.AutosaveAsync`: the draft as it stood becomes a checkpoint when it was last written in an earlier bucket
  of `Aronia:History:AutosaveInterval`). Writes that aren't edits (schema actions) pass `autosave: false`. Checkpoints
  share the part's version numbers, so a test that counts version numbers after moving the clock sees them. Restoring a
  version is a patch through `UpdateEntryHandler.ApplyAsync`; keep it that way (field permissions, validation, merge).
- A write that changes more than one part in an existing entry completes through `DraftCompletion.CompleteAsync`: one
  revision, each part's row and draft saved and its `entry.draftSaved` emitted in order, matched-list carry handed off,
  and the layer projected once. Build the patch and validation in the handler; don't repeat that sequence. Creates keep
  their own part and event order.
- Draft documents and a preview stack's overlay share one projection: `DraftProjection.BuildAsync`. A layer writes
  what it builds; `StackOverlayBuilder` merges an entry's drafts across a stack's layers and builds from the merge,
  per request. Change how drafts project there, and keep `QueryProperties`' preview-equivalence test green
  (`ARONIA_PROPERTY_ITERATIONS=300`). The overlay loads its entries in bulk (`IContentStore.GetEntryInputsAsync` and
  `EntryLoader.Load(ctx, inputs, layer)`, the same view `LoadAsync` builds) on the Query pool; don't add per-entry
  queries to it. `OverlayBenchmark` (`ARONIA_PERF=1`) measures it by overlap. The document body published and draft
  documents share (merged values, computed values, stored shape, serialization, reference ids, sort keys) is
  `DocumentAssembly`; change those rules there, not in the callers.
- Derived draft routes (`draft_routes` with `derived_from`: a page's path in a layer that moves something above it) are written by
  `DraftProjection.SaveDerivedAsync` only, as differences, under `LockDraftRoutesAsync` (ADR 0022: a publish or discard takes it for
  every layer, a write that moves pages in a layer for that one), taken before any draft document is written. A refresh derives
  its own entries' rows (`DeriveForAsync`, from each page's ancestors in bulk); the whole subtree is derived only when the moved page
  itself is written. `DerivedDraftRouteTests` counts the round trips and holds a rename against a publish. On Postgres, what asks for a list of
  entries' draft routes in a layer, site or locale goes through `DraftRoutesOf` or `DeleteDraftRoutesOf` (`PostgresContentStore.Routes.cs`), never a join with a list of keys: a move has
  often just written them all, so the statistics are from before (`StaleStatisticsTests`).
- Which layer a revision was written in is read from the event log (`IEventStore.IsRevisionOfAnotherLayerAsync`, both providers; [06](../../../../docs/spec/06-api.md#concurrency-and-idempotency)),
  and a `baseRevision` of another layer is refused. So a write to a draft takes a revision for one layer only and emits `entry.draftSaved` (or
  `changeset.entryAdded`) with it, in the order of the entry's revisions; a number every view may show (a publish's, a schema plan's) has no such event.
  The property suite's `RevisionModel` holds it.
- Edit leases (M11-D, `EditLeases`, [13](../../../../docs/spec/13-admin.md#edit-leases)): every draft write to a part checks its live
  leases with `EditLeases.CheckWriteAsync`, called from the core's draft-writing helpers only (`EntryWrites.SaveDraftAsync`,
  `DraftDiscards`, `Forking.WriteForkAsync`), never from handlers; a new way to write, discard or fork drafts goes
  through them or calls it. Others' leases become `ctx.Warn` (`leasedBy`), which the executor attaches to results that
  implement `IWarningResult`: give a new write result `Warnings` and that interface. With `Aronia:Leases:Blocking` the
  check refuses (`draftLeased`). The property suite's `NoteModel` predicts both (`ProgramRunner(host, blockingLeases)`);
  extend it with a new draft write path.
- `entries.find`'s sort keys (`entry_find_keys`, M11-A2) are derived: `refresh_entry_find_keys` is
  their definition on Postgres, `SqliteContentStore.FindKeyEntries`/`InsertFindKeys` on SQLite, and the content store calls it at commit for the entries a transaction wrote. A new writer of
  entries, parts, drafts, versions or documents must reach that bookkeeping (go through the store's write paths); the
  property suite's `FindKeysSql` invariant fails otherwise. `EntryFindBenchmark` (`ARONIA_PERF=1`) measures it.
- **Whoever chooses a sort key takes `LockPlacementAsync` under the parent first**, every placement goes through `SiblingPlacer`, and a new way to create, move, unplace
  or re-key a page writes its drafted place (`SetDraftPlaceAsync`). A new way to place or publish a tree page keeps `effective_visibility` in step. The whole rules are
  in the tree and visibility notes of [Query](../../Query/AGENTS.md).
- Matched-list keys settle in `MatchedLists.KeySettlement` from `Drafts.Prepare`; lists carry by key in `MatchedLists.Carry`, nested lists match earlier items anywhere. `MatchedWrites.Context` seeds variant lists, plans carries; `CarryPlan.SaveAsync` saves and checkpoints lost texts. Field ops mint keys only for inserted keyless or null-keyed component or plain-object items; non-text keys and free-form JSON get none. Change both together for a new write path.
