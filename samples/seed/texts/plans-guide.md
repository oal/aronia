Plans are how content moves between environments: a seed, an import, an export.

## One changeset

A plan's steps go into **one changeset**, published in one transaction, so a plan is never half live.

## Idempotent

Every step upserts by a deterministic id, so applying a plan twice changes nothing the second time.
