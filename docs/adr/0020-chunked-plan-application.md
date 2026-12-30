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
- A run refused with a problem that wrote nothing removes the changeset it made, with a `changeset.abandoned`
  event, so a refused run leaves none behind; if recording the failure is refused (as when its actor was disabled or
  its token revoked), the changeset stays so the plan resumes. A cancelled run, a run given up as `runInterrupted`
  and an unexpected internal error keep theirs. A corrected plan applied over the untouched changeset of a failed or cancelled run of the
  same actor replaces it: the changeset is abandoned first, and the plan applies from step 0 in its own. It is
  abandoned rather than reused because a key or field dropped in the correction would otherwise stay in the
  changeset and be published. Only that actor's own plan output goes: the changeset is open at version 1, that actor
  is its only author, it has no live lease or saved version, no queued or running run names it, and nothing in it is
  newer than the run's end. Anything else keeps the changeset, and a plan colliding with it is refused with
  `entryInAnotherChangeset`.
- Content migrations follow the same rules, since they build their changes with the same plan builder.
