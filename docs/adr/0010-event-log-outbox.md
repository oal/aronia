# A transactional event log in Postgres

Every state change appends events in the same transaction. Consumers (webhooks, cache purge, search indexing,
read-model rebuilds, modules, the change feed, sync) follow the log with cursors, woken by `LISTEN/NOTIFY`. The event
log is also the audit trail. An in-process bus that emits after commit loses events on a crash and never sees
writes from other processes. An activity log that misses drafts, or an audit that is only a log category, can't be queried.

## Consequences

- No message broker is required. Throughput is bounded by Postgres, which is ample for a CMS.
- Consumers must handle in-flight transaction visibility, so they read to a snapshot horizon and never skip late
  commits.
