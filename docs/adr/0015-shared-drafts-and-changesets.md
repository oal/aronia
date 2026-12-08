# Shared drafts for everyday editing, forked changesets for planned work

Each part (an entry's invariant part, or one locale's variant) has one **shared draft** that everyone edits by
default, and any number of **changeset drafts** forked into named changesets. Every draft records which fields it
changed relative to the published version it started from. Publishing (an entry's shared drafts, or a whole changeset) applies
exactly the changed paths. A field changed both in a draft and in a later publish gets a conflict marker. Agent
clients write to a per-client changeset by default. This replaces ADR 0004 ("every write belongs to a changeset",
with personal default changesets), after comparing how established CMSs handle drafts:

- **Shared draft per document is the norm.** Sanity, Contentful, Storyblok, Payload, Strapi, WordPress and Umbraco
  all have one. Editors expect "the page's draft" to be visible to the whole team. Concurrency is handled by
  presence and locking (Payload locks documents by default; WordPress has post locking) or real-time co-editing
  (Sanity). WordPress pulled real-time collaboration from 7.0 as not robust enough.
- **Releases are forks.** In Sanity's Content Releases, a document version in a release is no longer connected to
  later draft or published changes. Contentful's Timeline doesn't carry changes to the current version into
  scheduled versions. Both leave scheduled versions to go stale.
- **Craft CMS** merges compatible canonical changes into drafts when they are loaded and keeps the draft's own
  edits. That is the behaviour we want, made explicit with field-level patches and conflict markers.
- **Drupal Workspaces** avoid merging by locking an entity to one workspace, so Live can't be edited meanwhile.
  We rejected that.

## Considered options

- **Personal default changesets (ADR 0004):** clean review boundaries, but editors don't see each other's
  unpublished edits, which none of the CMSs above do.
- **Shared draft only, no forks:** simplest, but campaigns, migrations and agent proposals need isolation.

## Consequences

- There are two write targets (shared, or a changeset), so every write API states which one it used.
- Drafts are mutable. Immutable versions are made at publish and at draft checkpoints.
- Path-based patches let API and agent writes merge safely under concurrent edits. Edit leases cover
  interactive editors, and real-time co-editing can be layered on later.
- Field-level merge and conflict markers are core complexity that needs thorough tests.
- **v1 scope:** a draft is stored as a full snapshot plus the list of changed top-level fields. Merging and
  conflicts work per top-level field, and a component list counts as one field. Merging inside lists by component
  key, and materialised preview documents, come after v1 if needed. The stored change list and the API already have
  the shape for them, so neither change will break clients.
