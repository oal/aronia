# GraphQL

The read-only GraphQL schema, query compilation, and trusted documents.

> **At a glance**
>
> Queries at `/api/query/v1/graphql` compile to the same execution plan as the REST Query API and share its visibility rules, `ETag`s, and cache tags. GraphQL is strictly read-only; all writes go through the [Authoring API](/docs/topics/apis).
>
> - Outside `development`, only [trusted documents](/docs/ref/graphql#trusted-documents) are accepted by default: extract them with `dotnet aronia codegen --graphql-documents`, register them with `dotnet aronia graphql register`, and execute them by SHA-256 hash.
> - [Introspection](/docs/ref/graphql#ad-hoc-queries-and-introspection) is always off outside `development` (`refused`/`introspectionOff`); use the build-generated `aronia.graphql` or `GET /api/query/v1/graphql/schema` instead.
> - Send queries over [`GET`](/docs/ref/graphql#endpoints-and-http-contract) for shared caching (`POST` is not cached); executor request errors return HTTP `400` under `application/graphql-response+json` and `200` under `application/json`. Other pre-execution failures keep a 4xx problem status only under `application/graphql-response+json`; `401` and `403` keep theirs under either media type, and all other problem statuses return `200`. Field errors return `200` with Aronia's `code` and `reason` in `extensions`.
> - Documents are [bounded](/docs/ref/graphql#caching-and-limits) by default: length (16,384 chars), depth (16), root fields (10), and a post-variable cost budget (20,000).

The GraphQL endpoint at `/api/query/v1/graphql` serves published content as a query over the [Query API](/docs/ref/query-api) engine. It is strictly read-only: all content writes go through the [Authoring API](/docs/topics/apis). Every GraphQL query compiles each root field to the same engine call a REST request would make, sharing its visibility rules, `ETag`s, and cache tags, with GraphQL-specific document and cost limits on top. Outside `development`, only trusted documents are accepted by default.

```graphql
query Article($path: String!) {
  resolve(site: "main", path: $path) {
    __typename
    ... on EntryRoute {
      entry {
        ... on Article {
          heading
          publishedOn
          author { name }
        }
      }
      route { path canonical }
    }
    ... on Redirect {
      location
      status
    }
    ... on Gone {
      locale
    }
  }
}
```

## Endpoints and HTTP contract

| Endpoint | Method | Behavior |
| --- | --- | --- |
| `/api/query/v1/graphql` | `GET` | Executes queries over cacheable HTTP GET. Accepts `id` or `documentId` for trusted documents, `query` for ad-hoc queries, and optional `operationName`, `variables` (JSON), and `extensions` (JSON). |
| `/api/query/v1/graphql` | `POST` | Accepts a JSON body: `{ "documentId": "…", "variables": { … } }`, `{ "id": "…", "variables": { … } }`, or `{ "query": "…", "operationName": "…", "variables": { … } }`, with optional `extensions`. `query` and a trusted-document id (`documentId` or `id`) are mutually exclusive. Shared caches do not cache `POST` responses. |
| `/api/query/v1/graphql/schema` | `GET` | Serves the current schema SDL (`application/graphql; charset=utf-8`) with an `ETag` of the read schema's manifest hash. |

Responses use `application/graphql-response+json`, or `application/json` if the client accepts only `application/json`.

> **Note: Request errors are 400 only under the GraphQL media type**
>
> Under `application/graphql-response+json`, executor request errors (parse, validation, variable coercion, and shape/cost limit failures) return HTTP `400` (`200` under `application/json`).

Invalid tokens (401) and ad-hoc refusals (403) keep their problem status under either media type. Other 4xx pre-execution failures (such as a bad document id) keep their problem status only under `application/graphql-response+json` and return `200` under `application/json`; a 5xx problem status returns `200` under either media type. Field-level problems return HTTP `200`; engine field problems carry `errors[].extensions` with Aronia's `code`, `reason`, `status`, and `hint`, while GraphQL-layer field errors carry `code` and `reason`, plus `hint` when set, and no `status`.

## Root query fields

The generated `Query` type mirrors the REST Query API:

| Field | Return type | Purpose |
| --- | --- | --- |
| `resolve(site, path!, locale)` | `ResolveResult` (`EntryRoute | Redirect | Gone`) | Resolve a path to an entry, route, and breadcrumbs, a redirect, or `Gone` (`410`). |
| `entry(id!, site, locale)` | `Entry` | Fetch one entry by UUID. Standalone components are not fetchable this way: component types do not implement `Entry` in the GraphQL schema (they are fetchable by id over REST). |
| `entries(site, locale, types, where, sort, first, after, offset)` | `EntryConnection` | List entries across multiple types using system filters and sorts. `first` is 1 to 500 (default 50); outside that range is a field-level `badInput` error. `offset` skips that many entries, up to `Aronia:Query:MaxOffset` (10,000 by default), and cannot be combined with `after`. |
| `<pluralType>(site, locale, where, sort, first, after, offset)` | `<Type>Connection` | Per-type listing with `[Filterable]` and `[Sortable]` inputs (e.g. `posts`, `people`). `first` is 1 to 500 (default 50); outside that range is a field-level `badInput` error. `offset` skips that many entries, up to `Aronia:Query:MaxOffset` (10,000 by default), and cannot be combined with `after`. |
| `<singletonType>(site, key, locale)` | `<Type>` | Fetch a site singleton. Keyed singletons such as `menu` take a required `key: String!`; unkeyed ones have no `key` argument. |
| `tree(site, root, depth, locale, first, after)` | `TreeConnection` | Walk a site's page tree (`nodes { entry depth hasChildren }`, `pageInfo`, `treeVersion`). `depth` defaults to every level, at most 64; `first` is 1 to 500 (default 50); outside that range is a field-level `badInput` error. |
| `search(site, locale, q!, types, where, mode, prefix, first, after, offset)` | `SearchConnection` | Search `[Searchable]` fields on entries, embedded components and plain objects, plus searchable references' published titles (shared components not followed). Supports `FTS` (default), `SEMANTIC` and `HYBRID`, filtered by `EntryWhere`; `prefix: true` enables search-as-you-type. `first` is 1 to 500 (default 50); an invalid `first` or `offset` is a field-level `usage`/`badInput` error. See below for `offset` and totals. |
| `<type>Counts(site, locale, by!, where, first)` | `ValueCounts` | Count a type's entries by one field, sorted largest first (for example, `postCounts`). Generated for listable types with at least one countable field. Returns `items { count value }` and `more` (`first` is 1 to 500 (default 50); outside that range is a field-level `badInput` error). |

`SEMANTIC` and `HYBRID` search need [vector search](/docs/how-to/semantic-search) (`Aronia.Search.Vector` / `AddVectorSearch()`) and a ready index. Without one, or while the index is not ready, they return a field-level `notSupported` error.

Listing connections (`entries` and the per-type lists) expose `nodes`, `pageInfo { endCursor hasNextPage }`, and `totalCount`. Selecting `totalCount` runs an extra count query, which costs 2,000 in the cost budget and ignores `offset`. Their `sort` inputs match the Query API: titles and `[Sortable]` text fields follow the language's alphabet. An invalid `offset` (negative, over the maximum, or combined with `after`) is a field-level `usage`/`badInput` error at `/offset`.

`SearchConnection` has `nodes`, `hits`, `pageInfo`, `totalCount`, and `totalKind: SearchTotalKind` (`EXACT`, `MORE_THAN`, `RANKED`); selecting either `totalCount` or `totalKind` asks for the count, which costs 1,000 and mirrors the REST `total`/`totalKind`. `totalCount` is the number of hits a reader can page through; `MORE_THAN` means there are more than the newest 1,000 matches, and `RANKED` means the total is how many semantic/hybrid documents were ranked. `TreeConnection` has `nodes`, `pageInfo`, and `treeVersion`, and no `totalCount`. On `SearchConnection`, select `hits { node snippet { text section matches { start end } } }` for excerpts.

In `<type>Counts`, `by` is a per-type enum (such as `PostCountBy`) of `[Filterable]` references, reference lists, lists, enums, and booleans, except lists of points (`geo`). A hidden field still appears in the enum but is refused with `fieldHidden` when read. Each item's `value` is `CountedEntry { id type title url }`, `CountedString { string }`, `CountedNumber { number: Float! }`, or `CountedBoolean { boolean }`, and `more` indicates whether `first` omitted any values.

`ValueCounts` has no paging. A count costs 2,000 plus the effective page size (`first`, default 50, 1 to 500; values outside the range are refused) in the cost budget. The same counts are available at `GET /entries/counts` in the [Query API](/docs/ref/query-api).

## Schema generation

Building the model project writes the GraphQL SDL to `aronia.graphql` alongside `aronia.schema.json`:

- Every entry, page, and asset type implements `Entry` (`id`, `locale`, `sys`).
- Component interfaces become GraphQL unions only when they have members; reference interfaces become GraphQL interfaces implementing `Entry`, carrying only shared fields whose rendered type is identical across all implementers. A field that allows multiple component types also gets a per-field union.
- Customize a type's plural listing field name with `Plural`: `[Entry("person", Plural = "people")]`.
- Fields renamed with `[RenamedFrom]` remain available as `@deprecated` aliases, and `[Retired]` fields are marked `@deprecated` until pruned.
- Computed values become output fields beside the type's fields and return their stored published values.

> **Warning: Computed values do not inherit source visibility**
>
> Computed values are public stored fields and are not restricted by the visibility of the fields they derive from. Give a computed value its own `[Visibility]` if it derives from restricted fields.

## Trusted documents

Outside development, the GraphQL endpoint accepts only **trusted documents** by default. Extract query documents from the front end with [`dotnet aronia codegen`](/docs/ref/cli) (`--graphql-documents <glob>`, repeatable; default from `codegen.graphql.documents` when `--graphql` is passed or `codegen.graphql` is set in `aronia.json`), then register them during deployment with [`dotnet aronia graphql register`](/docs/ref/cli). Callers execute registered documents over cacheable HTTP GET using their lowercase hex SHA-256 hash:

```http
GET /api/query/v1/graphql?id=<sha256>&variables={"path":"/blog/hello"}
```

The endpoint accepts `id`, `documentId` (with or without a `sha256:` prefix), or Apollo's `extensions.persistedQuery.sha256Hash`. Registration is idempotent and append-only.

Run `dotnet aronia graphql ls` to check a page of registered documents against the host's current schema and flag any queries broken by a model change. It checks 50 documents at a time by default (up to 200 with `--limit`); follow a `(more: …)` line with `--after <next>` until none remains.

## Ad-hoc queries and introspection

In `development`, ad-hoc `query` documents and GraphQL introspection (`__schema`, `__type`) are enabled by default. `Aronia:GraphQL:AdHoc` and `Aronia:GraphQL:Introspection` can turn them off.

> **Note: Introspection is off outside development**
>
> In every non-development environment, introspection is always disabled and returns `refused`/`introspectionOff`.

Use the committed `aronia.graphql` or `GET /api/query/v1/graphql/schema` instead. Ad-hoc queries are also disabled by default (`refused`/`adHocDocumentsOff`), though a site can enable them for callers with a read or preview token via `Aronia:GraphQL:Sites:{site}:AdHoc`.

## Caching and limits

GraphQL responses follow the same caching contract as REST. Successful (executed) responses return a strong `ETag` (`304` on `If-None-Match`), `Cache-Control`, `Vary: Authorization` (plus `Aronia-Visitor-Groups` when the request names it), `Aronia-Schema`, and cache tags in both the configured header and `extensions.cacheTags`. Passing a preview token (`arp_…`) overlays drafts and sets `Cache-Control: private, no-store`. As in REST, a listing or count whose `where`, `sort`, or `by` uses a field with visibility restrictions is `private` for an admitted reader.

Documents are bounded before and after variable binding using defaults under [`Aronia:GraphQL`](/docs/ref/configuration): 16,384 characters, 4,000 tokens, 4,000 syntax nodes, 500 fields, 64 aliases, 1,000 expanded selections, nesting depth 16, and 10 root fields. Separately, the executor allows at most 4 directives per location; this cap is not configurable under `Aronia:GraphQL`. After variables are bound, the root fields together must fit the [cost budget](/docs/ref/query-api#cost-budget) that REST and batches use too (`Aronia:Query:CostBudget`, 20,000). Separately, under `Aronia:Query`, `MaxWhereTerms` defaults to 1,000 and `MaxRequestBytes` to 64 KiB (the POST body limit).

Source: https://getaronia.com/docs/ref/graphql
