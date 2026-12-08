# Separate Query and Authoring APIs

Websites read through a Query API (REST and GraphQL, [ADR 0017](0017-one-query-engine-rest-and-graphql.md)) that serves only published content (or an explicit preview overlay with a
preview token). It is cacheable and tagged, and has its own tokens and response shape. Everything else uses the
Authoring API. Serving both from the same endpoints, with defaults that depend on who is asking
(signed-in callers get drafts), causes draft leaks, draft responses cached as public, and visibility filtering
spread across many helpers.

## Consequences

- There is no "logged in, so you see drafts" mode anywhere in the Query API.
- The read path can be optimised independently ([ADR 0013](0013-projected-published-documents.md)) and mapped
  on its own host.
