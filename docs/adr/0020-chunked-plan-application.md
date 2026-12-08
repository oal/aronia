# Plans write into their changeset in chunks; the publish is the atomic step

Applying a plan or a content migration writes its steps into the plan's changeset in **chunks**, a configurable
number of steps per transaction, as a resumable [run](../spec/06-api.md#long-running-operations). Atomicity comes
from the changeset: nothing reaches published content until the changeset is validated and published, and that
publish is one transaction. Steps upsert by deterministic id, so re-running a failed or interrupted plan resumes it
and repairs whatever is missing.

The first version of the spec applied a whole plan in one transaction. A 50,000-entry import or migration would
then hold row locks and an open transaction for minutes. That holds back the event log's in-flight horizon
([10 Platform](../spec/10-platform.md#event-log)), so every consumer (webhooks, cache purges, search indexing)
stalls until it ends. Its dry run would have to do all of that work twice.

This amends principle 5 ("a dry run is the real run, rolled back") for large plans only.

## Considered options

- **One transaction per plan (the first version):** simple and atomic, but it doesn't scale, and the atomicity it
  buys is already provided by publishing the changeset.
- **Chunks without a changeset (each chunk publishes):** fast, but a failure leaves half a plan live.

## Consequences

- **Small plans** (at or under `Aronia:Plans:DryRunStepLimit`, default 500 steps) keep the transactional dry run:
  the whole plan runs in one transaction and is rolled back, with a result per step.
- **For any plan,** the unpublished changeset is the reviewable result: its diff, validation and preview show
  exactly what publishing will do. `publish: true` in the plan publishes it after validation.
- A failed run leaves the changeset partially applied, never published. The run reports the last applied step,
  and applying the plan again continues from there.
- Content migrations follow the same rules, since they build their changes with the same plan builder.
