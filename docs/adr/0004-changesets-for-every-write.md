---
status: superseded by ADR-0015
---

# Every write belongs to a changeset

Drafts and structural changes (create, move, unpublish, delete, restore) always live in a changeset: a named one, or
the actor's default changeset for that client. Publishing is per changeset, or per entry within one, and atomic.
Drafts record the paths they changed, and publishing applies only those paths, with field-level conflict detection.
A model with one shared draft, publishing whole versions and projects bolted on with two inconsistent publish
behaviours forces clients to track `pendingDraft`, `newerPublished`, `--include-draft` and `leftOut` flags. Making changesets
the unit of change gives atomic releases, previews, approvals, agent review and test isolation from one concept.

## Considered options

- **A single shared draft per entry:** simplest, but publishing can carry other people's edits,
  and releases need a second mechanism.
- **Full content branching (git-like environments):** powerful, but heavy for editors and for storage.

## Consequences

- Default changesets keep "edit → publish" a two-step flow.
- Editors may expect a shared draft per page. How collaboration works is an open question (roadmap).
- Merge logic (changed paths, components keyed) is core complexity that must be tested thoroughly.
