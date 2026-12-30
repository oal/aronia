# Event handlers

- Internal batch consumers (search, vector search, webhook dispatch) share `EventConsumerLoop` (`EventConsumerLoop.cs`):
  it owns claiming, following the applied model, stopping beside another worker or an unready host, retrying a smaller
  batch, and acknowledging only after the consumer's work succeeds. A new internal consumer uses it; event handlers stay
  on `EventHandlers` (their transaction commits with the cursor, ADR 0030). `Aronia.Search.Vector` reaches it through
  `InternalsVisibleTo`, keeping it out of the public API. `EventConsumerLoopTests` hold the loop over a fake log.
- Event handlers (M18-A, `src/Aronia.Core/Events/EventHandlers.cs`, ADR 0030): a consumer per handler
  (`handler:{name}`), one transaction per event with the cursor's move, failures in `handler_failures` (written in a
  transaction of their own after the rollback). Tests run them as they do
  the other loops (`host.RunEventHandlersAsync()`, which first waits for the events to pass the cluster-wide horizon, as a single run after a write would otherwise miss them under a parallel run), then `JobScheduler.RunPendingAsync` for what the handler queued; `EventHandlerTests` hold the crash,
  park, block, restored-mode and loop-guard cases. Test database templates carry no `handler:%` consumer rows, so a
  handler starts where its test does. A new outbound consumer joins `EventHandlers.OutboundConsumers` (adoption
  moves them to the end of the log), and the core's own consumers keep blocking. Only `Actor.IsAronia` (Aronia
  itself) is trusted as stored; `system:{name}` actors go through every rule (approvals, leases, confirmations).
