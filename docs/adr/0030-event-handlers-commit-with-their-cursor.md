# Event handlers commit their writes with their cursor, and park what keeps failing

A site's own code reacts to events through **event handlers** ([10](../spec/10-platform.md#event-handlers)). Each
handler is a consumer of the event log with its own cursor (`handler:{name}`). Two parts of the design are hard to
reverse once sites depend on them.

1. **A handler's writes commit with its cursor.** The handler is given the claim's storage session. Whatever it writes
   there, above all queueing a job, commits in the same transaction that moves its cursor past the event. If the
   handler fails or the process dies, both roll back. So a handler's effects inside Aronia happen exactly once, while
   the handler itself may run more than once. Work outside Aronia (HTTP, email) belongs in a job the handler queues,
   because jobs have retries, timeouts and a run record. A handler that calls out directly is at least once.
2. **A failing event is parked, not retried forever.** An event is retried with backoff while the cursor waits, so
   order holds during the retries. After the last attempt the event is parked for that handler (`handler_failures`)
   and the cursor moves on. A handler can opt into blocking (`OnFailure = Block`). The core's own consumers (search,
   vector, webhook dispatch) keep blocking, since a skipped event there would corrupt derived data.

## Considered options

- **An in-process bus, called after commit** (pogo's `eventbus`, Umbraco's notifications, Optimizely's content events):
  simple, but an event is lost when the process dies between the commit and the call, and each replica sees only its
  own writes. Rejected: the event log already gives durability and order.
- **Handlers on the log, with the acknowledgement in its own transaction** (how the internal consumers work today):
  durable, but a crash between the handler's writes and the acknowledgement runs the writes again. Every handler would
  need its own idempotency for writes as ordinary as queueing a job. Rejected for handlers; the internal consumers
  stay as they are, being idempotent by construction (deterministic message ids, rebuilt documents).
- **Writes and cursor in one transaction** (chosen): exactly-once effects inside Aronia, and the common pattern (queue
  a job) needs no idempotency key.
- **Blocking on a poison event** (the internal consumers' behaviour): keeps strict order, but site code will throw, and
  one bad event would stop a handler for good. Blocking is kept as an option, not the default.
- **Skipping after N attempts without a record**: loses the event silently. Parking keeps it for replay.

## Consequences

- **Handlers must be quick.** A transaction gets its id at its first write, and while it is open it holds back the
  cluster-wide horizon every consumer reads below ([ADR 0022](0022-event-consumers-read-in-transaction-order.md)).
  So a handler that writes and then waits on something slow delays every consumer. Three measures bound this: each
  event commits in its own transaction, a handler that runs longer than 5 s logs a warning, and its timeout (default
  30 s) fails it. The rule "a handler decides, a job does" is in the docs, `AgentRules` and the starter's example.
- The claim's session is exposed to handler code. The executor stays the way to change content: handlers change it
  only through operations, as `system:{name}`, under the grants configuration gives that actor. A job queued through
  the handler's context acts with the handler as its origin, so the handler's loop guard covers what its jobs do too;
  a handler and a job therefore never share a name.
- Parked events are a new kind of state: operators need to see and replay them (`handlers.failures`,
  `handlers.replay`, the admin's System section), and doctor reports them.
- Ordering is per handler. Within one handler it holds except across a parked event, which is replayed out of order.
- Adopting a restored database moves every outbound consumer's cursor to the end of the log, not only the webhook
  dispatcher's.
- As built (M18-A): an operation run through `EventHandlerContext.ExecuteAsync` commits in its own transaction (the
  executor owns one per operation), so it doesn't share the cursor's commit: it is at least once, and the context's
  `IdempotencyKey` (`{handler}:{event id}`) makes a write happen once. Queueing a job does share it, so that stays the
  exactly-once path.
