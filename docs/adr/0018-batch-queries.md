# REST batch queries in the Query API

The Query API has a `batch` endpoint that runs up to 10 named sub-queries (resolve, entries, entry, tree,
singleton, search; since then routes and resolveUrl too) in one request, through the query engine. The response merges the sub-queries' cache tags and
uses the strictest `Cache-Control`. `GET` with a deterministic encoding is CDN-cacheable; `POST` is for large batches.
Loading a page shell in one round trip is the main reason REST users reach for GraphQL. Without `batch`, a team on
the typed REST client pays several round trips per SSR render. The idea came from a review of an alternative design.

## Consequences

- Sub-query failures are reported per key and don't fail the batch.
- Equivalence tests cover batch versus single calls, as they cover REST versus GraphQL.
