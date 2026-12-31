# Operations

Schema plans have their notes in [Schema](../Schema/AGENTS.md). Read [ADR 0022](../../../docs/adr/0022-event-consumers-read-in-transaction-order.md) before you change what locks, or in what order.

- New operations: a record with `[Operation]` and `[HttpEndpoint]`, at least one `[OperationExample]` (valid against
  its input schema) and `[OperationReasons]` for the typed reasons it returns, a handler, and an entry in
  `AroniaJsonContext` for its input and result. A write also needs a case in `tests/Aronia.IntegrationTests/WriteFixtures.cs`
  (its dry run must equal its real call). Then regenerate the OpenAPI document (`ARONIA_UPDATE_SNAPSHOTS=1` on
  `OpenApiTests`) and commit `docs/openapi/authoring.v1.json`, and run `gen:authoring` ([packages](../../../packages/AGENTS.md)). The generator does the binding; the HTTP route appears
  on its own. Give inputs nullable properties instead of initializers (`int? Limit`): the source-generated JSON
  contract sets every init-only property. An input that takes more than 1 MiB says so (`MaxInputBytes`), and a list or text that work grows with has
  `[MaxItems]` or `[MaxLength]` ([06](../../../docs/spec/06-api.md#input-limits)). A new typed reason needs an entry in `ReasonCatalog`.
- The live stream and presence are catalog operations by the same rules. `presence.report` and `presence.leave` are `NoAgents`.
- Authorization lives in the executor's policy (scopes, then permissions: the operation's, its `Permissions`, and
  `IRequiresPermissions` on the input); field permissions are checked in `EntryWrites.CheckFieldWrites`, and `FieldRights`
  keeps the nested values a write leaves out and its actor can't change (every caller of `EntryWrites.PatchAsync` passes it;
  `ProtectedNestedValueTests`). Don't check rights in handlers or endpoints. Confirmation (`ctx.RequireConfirmation`) is for rules that need what a dry run
  showed to be confirmed; it is not a boundary.
- An operation runs with the token, user and grants as they are once the request's body is here ([09](../../../docs/spec/09-security.md#identity)): the executor
  asks `TokenAuthenticator.CurrentAsync` itself, so what runs operations needn't. A surface that waits after signing its caller in (for a body, for a person)
  and then does something else asks `OperationExecutor.CurrentAsync`, or signs them in again. What narrows an actor (`Actor.ConfinedTo`, say) is kept by it: a new
  such property that depends on the grants is read again there. `HeldRequestTests` hold every surface.
  An operation that changes what a user may do (sets their grants, disables or deletes them) implements `IChangesAccess` on its input, and the executor takes that user's
  access lock exclusively with the actor's own, in id order: never lock it in a handler. Code outside the executor takes it before any other lock, as `UserAccounts`
  does ([ADR 0022](../../../docs/adr/0022-event-consumers-read-in-transaction-order.md), step 1).
- Grant limits (M21-A, [09](../../../docs/spec/09-security.md#grant-limits-m21)): the executor checks a permission against what
  any grant gives somewhere; where each entry is decides the rest, through `EntryLimits` (core) asking the policy's
  `AuthorizeEntries` (`GrantLimitRules.Decide`) with the entry's `EntryPlace` in the layer written. A create first asks
  about its site alone (`EntryLimits.RequireSite`, the policy's `AuthorizeSite`), before anything of the site is looked up
  (`CreateEntryHandler`, a plan's `RequireStepSiteAsync`). The checks sit at
  the shared choke points (`EntryWrites.SaveDraftAsync`, creates, `entries.move`, `Publisher`, `ChangesetPublishing`,
  approvals, recorded deletes and restores, discards, forks, removing and abandoning); a new way to write, move, publish
  or decide on entries goes through one of them or calls `EntryLimits` itself, and does nothing for actors without a
  limited grant (`EntryLimits.Unlimited`). A check over many entries reads their chains together (`ChainReads.PrefetchAsync`), never one by one. A limited grant never gives a platform permission (`Permissions.Platform`).
  The checks: `GrantLimitTests`, the matrix's limited actors, and the property suite's own-entries writer
  (`NoteModel.Foreign`) and subtree mover (`LimitedMove`). M21-B: the admin reads what the core says the actor may change per
  entry (`entries.get`'s `sys.rights`, `sites.tree` items' `rights`, from `EntryLimits.RightsAsync`; only for limited
  actors) through `packages/admin/src/model/rights.ts`, never a limit rule of its own; People's limited grants are
  `pages/Grants.tsx`. `M21AFixTests` holds the verification fixes; `E2E_ONLY=m21b` runs its admin flow.
- An operation reads and writes through `ctx.Session` only: one that waits for another connection of its own pool while it holds its own stops every
  operation once as many run at once as the pool has connections (#427). The two tests that run every operation do so with one connection
  (`OneOperationsConnection`), where such a wait fails with "The connection pool has been exhausted". They see the passkeys'
  only refused, and no restored database: `A_passkey_is_added_with_one_connection_for_operations` and `RestoredModeTests` have those (#441).
- Every `refused` problem an operation ends with is recorded as `operation.refused` by the executor (`RecordRefusalAsync`, as often as `RefusalLimit` takes it):
  never record one in a handler. A module that keeps rows by user registers an `IUserRecords` (`users.delete` calls it), and one that sends anything to an address
  from configuration an `IUnencryptedConnections` (the startup warning, [09](../../../docs/spec/09-security.md#unencrypted-connections)).
- State a confirm token binds to comes from `ctx.Observe` (entries as loaded, changesets as read, a schema plan): an
  operation reading other state that its effect depends on should observe it too.
- Entry and changeset locks are advisory and must be taken before a transaction's first write (the store throws
  otherwise; ADR 0022). Resolve the write target with `WriteTargets.ResolveAsync(..., entry: id)`, which takes the
  locks in order, then load the entry without locking again.
- Entry locks ([ADR 0022](../../../docs/adr/0022-event-consumers-read-in-transaction-order.md#many-entries-179)): every `LockEntriesAsync` also tries for a share of one
  covering lock, and takes it exclusively, instead of a lock per entry, above a quarter of the server's lock table. A writer without its share throws `EntriesBusyException` (`IStorage.IsEntriesBusy`),
  and the executor waits without a connection for a turn (`IStorage.WaitForEntriesAsync`; the process's `EntryQueue`, a third of the operations pool, in order) and
  runs it again in that turn (`BeginAsync(turn)`): its first `LockEntriesAsync` is one statement that waits in Postgres' queue for the share (two seconds) before its entries,
  then for each entry at most `deadlock_timeout` / (2 × entries), so it gives up before a holder of one that waits for the covering lock looks for a deadlock. Up to `Aronia:Storage:EntriesWait` in all, then it answers `entriesBusy` (a run's chunk waits on); a loop outside the executor that locks entries
  treats it as transient. Lock many entries with one `LockEntriesAsync`, never in a loop,
  and take no other advisory lock per entry (Postgres' lock table would run out). Take the publish lock before entry locks: the store throws otherwise. `ManyEntryLocksTests` runs
  on a server of its own with a tiny lock table; its `A_plan_moves_40000_pages` (`ARONIA_PERF=1`) measures a plan over many pages.
- Some readers don't get personal data (`Actor.WithholdsPersonalData`; the admin's assistant is one): the executor runs `EntryLoader.Withhold` on every result, replay and
  thrown problem. A new result type that carries field values, or text from an exception or a receiver, gets a case there and a line in `WithheldResultTests`.
