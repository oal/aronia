---
status: superseded by ADR-0017
---

# Typed REST with a generated SDK, no GraphQL in v1

Delivery is resource-oriented REST with a compact `select` projection syntax, typed `where` filters, cursors and
cache tags. A generated TS client infers result types from a typed selection object. In practice, a second GraphQL surface doubles the
delivery surface for one consumer and produces a disproportionate share of access-control, complexity-limit and N+1
fixes. HTTP caching and cache tags are also simpler with GET resources. `select` covers the field-selection benefit
that makes GraphQL attractive.

## Consequences

- Reference expansion depth and selection are bounded server-side.
- A GraphQL module over the delivery read model stays possible later (open question).
