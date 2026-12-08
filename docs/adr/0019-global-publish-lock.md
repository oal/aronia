# One global lock serialises changes to published state

Every operation that changes published state takes one transaction-scoped Postgres advisory lock before it
validates: an entry publish, a changeset publish (immediate or scheduled), unpublish, delete and restore. Draft
writes, plan application into a changeset, and reads don't take it. Validation then runs against a published state
that can't change under it, and the lock is released when the transaction commits or rolls back.

Writes run under `READ COMMITTED` with row locks on the parts they change. That protects each part, but not the
rules that span entries. Two concurrent transactions can each pass validation and together break a rule. For
example, one publishes an article whose required reference points to an author while the other unpublishes that
author. Each sees the other's state as it was before, both commit, and a required reference in published content
no longer resolves ([03 invariant 6](../spec/03-content-model.md#invariants-summary)). `[Unique]` and validation
against scheduled changesets have the same race.

## Considered options

- **One lock per site:** less contention, but shared entries are used from every site, so unpublishing one would
  need every site's lock. The ordering rules would be easy to get wrong.
- **`FOR KEY SHARE` locks on every referenced part, plus value locks for `[Unique]`:** maximum concurrency, but
  each rule needs its own correct locking, and a missed one is a silent integrity bug.
- **`SERIALIZABLE` for publishing transactions:** correct, but serialization failures on large publishes would
  retry a lot of work, and dry runs would fail in confusing ways.

## Consequences

- Publishes run one at a time per installation. A changeset of 500 changes holds the lock for about 2 s (the
  [publish bar](../spec/01-vision-scope.md#quality-bars)), which suits a single tenant.
- Database constraints still back the rules that are cheap to express there, such as unique canonical routes.
- The executor records lock wait time as a metric (`aronia.publish.lock_wait`). Finer locking is a later
  optimisation if the metric shows contention, and it doesn't change the API.
- A dry run of a publish takes the lock too, because it is the real run rolled back. Dry runs are short, so this
  is accepted.
