# Query API

Path resolution, filtered listings, field selection, page trees, search, counts by a field, and batched queries.

> **At a glance**
>
> The REST Query API serves published content under `/api/query/v1` (under `/__aronia/api/query/v1` in a Razor or site-only host) without a token, unless the site is listed in `Aronia:Query:PrivateSites`. Pass a read token (`arr_…`) for a private site or members-only content, or a preview token (`arp_…`) to overlay drafts, and read the same content from .NET code with [SiteReader](/docs/how-to/read-content-in-dotnet).
>
> - [Path and URL resolution](/docs/ref/query-api#resolve-a-path-or-url) returns redirects as JSON (`kind: "redirect"`) instead of HTTP redirects, so the front end controls the response, and retries a path in another letter case once.
> - [`where` filters](/docs/ref/query-api#filtering-where) only accept system fields and fields marked `[Filterable]`, and `sort` only system fields and fields marked `[Sortable]` (not decimals, references, or lists); references return as stubs unless expanded with [`select`](/docs/ref/query-api#field-selection-select) (up to 3 levels deep).
> - Public engine reads include a strong `ETag` header (`304` on `If-None-Match`), and preview responses are `private, no-store`. See [Cache headers and tags](/docs/ref/cache-headers) for the cache headers and tags of every response.
> - Reads enforce a default 5-second statement timeout and a default 16,000,000-character expanded size limit, and [batched queries](/docs/ref/query-api#batching) run up to 10 sub-queries in one round trip (use `GET` with canonical JSON for shared caching).

The Query API serves published content under `/api/query/v1` (under `/__aronia/api/query/v1` in a Razor or site-only host). Published reads need no token unless the site is listed in `Aronia:Query:PrivateSites`. Pass a read token (`arr_…`) for a private site or members-only content, and a preview token (`arp_…`) to overlay a [changeset](/docs/topics/changesets) or changeset stack on published content.

The full OpenAPI 3.1 document for the Query API is served at `GET /api/query/v1/openapi.json`.

Code in the host reads the same content through `SiteReader` instead of HTTP, with the same filters, sorts, and limits. See [Read content from .NET code](/docs/how-to/read-content-in-dotnet) for the .NET method of each endpoint.

## Endpoints

| Endpoint | Purpose |
| --- | --- |
| `GET /sites/{site}/resolve` | Resolve a URL path to a page, breadcrumbs, and route metadata, or a redirect. |
| `GET /resolve?url=…` | Resolve an absolute `http`/`https` URL by configured site origin or alias. |
| `GET /sites` and `GET /sites/{site}` | List sites served by the host with locales, URL strategy, origins, and indexability. |
| `GET /entries` | List and filter published entries across one or more content types. |
| `GET /entries/counts` | Count how many entries have each value of a field. |
| `GET /entries/{id}` | Fetch a single entry by UUID (using the locale's fallback chain when needed). |
| `GET /sites/{site}/singletons/{type}` | Fetch a site singleton (pass `key` for keyed singletons such as menus). |
| `GET /sites/{site}/tree` | Walk a site's page tree in depth-first pre-order, paged. |
| `GET /sites/{site}/routes` | List canonical routes with `lastModified` and alternates for sitemaps and static builds. |
| `GET /feed` | Poll incremental published changes (`upsert` / `remove`) by cursor; pass `since=latest` to start at the current end of the log. |
| `GET /search` | Full-text, semantic, or hybrid search, filtered by a listing's `where`, with optional highlighted snippets. |
| `GET` / `POST /batch` | Execute up to 10 named queries in a single round trip. |
| `GET` / `POST /graphql` | Execute read-only [GraphQL](/docs/ref/graphql) queries on the same engine (`GET /graphql/schema` serves SDL). |
| `GET` / `HEAD /assets/{id}/{name}` | Stream a published asset file or an on-the-fly image transform. |
| `GET /media/policy` | Inspect unsigned image transform buckets, presets, and signed transform rules. |
| `GET /preview` and `GET /preview/stream` | Validate a preview token and stream live draft change events (SSE). |
| `GET /schema` and `GET /health` | Read the applied schema manifest and readiness status (`ready` or `schemaPending`). |

## Resolve a path or URL

Rendering a page takes a single call that resolves a URL path to either an entry or a [redirect](/docs/topics/redirects):

```http
GET /api/query/v1/sites/main/resolve?path=/blog
```

The response is `{ "kind": "entry", "entry": { … }, "route": { … }, "breadcrumbs": [ … ] }`, `{ "kind": "redirect", "location": "…", "status": 301 }` (plus `locale` when the location is a path of the site), or `{ "kind": "gone", "locale": "en" }` (for a manual `410` redirect). Redirects and gone results return HTTP `200` as data so the front end controls the HTTP response and status; a missing path still returns a `404` problem. On a site using `HostPerLocale`, pass `locale` because the path has no locale prefix.

The `path` parameter accepts raw or percent-encoded paths. Aronia percent-decodes the value once and matches the result, so both `/blåbær` and `/bl%C3%A5b%C3%A6r` match a redirect from `/blåbær`. An encoded slash (`%2F`) is never treated as a slash.

A path in another letter case is retried once with invariant-culture case folding. See [Addresses in another letter case](/docs/topics/redirects#addresses-in-another-letter-case) for the rules, stored uppercase paths, loop protection, and cache tags. See [Pages and routes](/docs/topics/routes) for full routing rules.

To resolve by hostname across multi-site or host-per-locale setups, pass the full URL to `GET /api/query/v1/resolve`:

```http
GET /api/query/v1/resolve?url=https://www.example.com/blog
```

Requests matching a configured site alias (`Aronia:Sites:{site}:Aliases`) return `{ "kind": "redirect", "location": "…", "status": 308 }` (plus `locale` when the matched locale is known) pointing at the canonical origin.

## Listings, filtering, and sorting

Query published entries with `GET /api/query/v1/entries`:

```http
GET /api/query/v1/entries?site=main&type=post&sort=-publishedOn&limit=3&select=heading,summary,publishedOn,authors{name}
```

| Parameter | Default | Description |
| --- | --- | --- |
| `site` | Host's only site | Optional when the host serves a single site. |
| `type` | All types | One content type key or a comma-separated list. When listing several types, `where` and `sort` accept only fields that every listed type filters or sorts as the same kind. |
| `locale` | Site's default locale | Locale to read. With a fallback chain, the listing also includes entries that exist only in a later locale of the chain, served in that fallback locale (indicated by their `locale` field). Add `where[locale]=nb` to keep only entries with content in `nb` itself. |
| `sort` | `-publishedAt` | System fields (`publishedAt`, `updatedAt`, `createdAt`, `firstPublishedAt`, `title`) and `[Sortable]` fields, with a leading `-` for descending order. See [Sorting](/docs/ref/query-api#sorting). |
| `limit` | `50` | Number of items to return, from `1` to `500`. |
| `offset` | `0` | Number of entries to skip, from `0` to `Aronia:Query:MaxOffset` (`10000` by default). Not with `cursor`. See [Paging](/docs/ref/query-api#paging). |
| `cursor` | none | Pagination cursor from a previous response's `next` field (`{ "items": [ … ], "next": "<cursor>" | null }`). |
| `count` | none | Pass `count=exact` to include `total` (adds a count query; it counts every match, ignoring `offset`). |

### Sorting

A sort name uses the content field when it is `[Sortable]` with the same kind in every queried type; otherwise it falls back to the system field of that name, or fails if none exists. `Decimal`, `Ref`, `Refs` and `List` fields never sort by content field (they fall back to a system field of the same name, or fail), and `sort` takes 1 to 4 fields. For example, `sort=title` sorts by the entry's title unless the type's own `title` field is marked `[Sortable]`.

- **Text collation:** the system `title` sort and `[Sortable]` text fields follow the alphabet of each document's own locale identically on PostgreSQL and SQLite. Missing, null, and empty text sort last ascending and first descending. See [Sorting text](/docs/ref/field-types#sorting-text) for language rules, numbers, and `aa`.
- **Range filter differences:** `where` compares stored values rather than sort keys, so a range filter and a sort can disagree (for example, on `Å`).
- **Cursors and ties:** a cursor from a sort that uses sort keys is bound to the key version; a cursor from another version returns `badCursor`. Entry ID breaks ties.
- **Publish timestamps:** `publishedAt` and `firstPublishedAt` record when the entry was published, except for imported content that kept its original publish date (see [Plans](/docs/topics/plans)). To pick up new content, follow the change feed instead of polling `where[publishedAt][gt]=…`.

### Paging

Cursor paging is the default and the best fit for "load more", exports, and full scans. Pass `next` to continue right after the last returned row. Combine `offset` with `count=exact` (`WithTotal()` in C#, `totalCount` in GraphQL) for numbered pages such as "page 3 of 24".

- `offset` skips that many entries using the same sort order and entry-ID tie-breaker as cursor paging. Pages over unchanged data never overlap or skip rows; if content changes between requests, entries may shift between pages.
- An `offset` past the end returns `items: []`, `next: null`, and the true `total` when requested. Responses still include `next`, so you can switch to cursor paging from any page.
- `offset` and `cursor` cannot be combined (even `offset=0`); sending both returns `usage`/`badInput` at `/offset`. An empty cursor is treated as omitted.
- The maximum offset is `Aronia:Query:MaxOffset` (10,000 by default). Higher values return `usage`/`badInput` at `/offset`; set it to `0` to allow only offset `0`. Beyond the limit, continue with `next` as `cursor`.
- Cache tags and `ETag` behavior are unchanged. Trees, routes, and the change feed support cursors only. Search follows the same offset rules with its own `total`/`totalKind` (see [Search](/docs/ref/query-api#search)). See [Lists in pages](/docs/how-to/astro-front-end#lists-and-menus) and [lists in Razor](/docs/how-to/razor-front-end#lists-and-menus) for complete examples.

### Filtering (`where`)

Filter by system fields (`id`, `type`, `parent`, `ancestor`, `publishedAt`, `updatedAt`, `createdAt`, `firstPublishedAt`, `locale`) and fields marked [`[Filterable]`](/docs/topics/content-model) using bracket syntax:

```http
GET /api/query/v1/entries?type=post&where[publishedOn][gte]=2026-01-01&where[tags][contains]=0195…
```

Supported operators are `eq`, `ne`, `in`, `nin`, `gt`, `gte`, `lt`, `lte`, `exists`, `contains`, `startsWith`, `containsText`, and `match` (at most 256 characters). Combine predicates with `and`, `or`, and `not`, such as `where[or][0][type]=post`. If a content field shares a name with a system field, `where` always targets the content field without falling back to the system field, so that field must be `[Filterable]` in every queried type. A non-filterable field returns a `400` usage error listing the allowed fields, omitting any shadowed system field from the hint.

`startsWith` and `containsText` ignore case and Unicode composition (Unicode 16.0 simple case folding, then NFC). `Æ` matches `æ`, and composed and decomposed `é` match each other. Accents are not ignored: `cafe` does not find `Café`. `%`, `_` and backslash are ordinary characters, spaces are not trimmed, and a missing value never matches.

`containsText` works on `[Filterable]` text and slug fields and takes 1 to 256 characters. An empty, null, non-string or NUL value is refused with `badInput`, and a list of texts is refused with `notFilterable`. Both operators read every entry of the type (there is no index), so they suit catalogs of up to some tens of thousands of entries; use [search](/docs/topics/search) when you want ranked or word-based matching.

In JSON payloads (such as a batch query or a webhook's `where`), each value must match the field's type. Passing a number or boolean for a text, slug, or time field returns `badInput` with a pointer to the value. The `id` field accepts `eq`, `ne`, `in`, and `nin`, so `where[id][in]=…` reads up to 100 entries by ID.

Search accepts the same `where` filter on the types it searches. Filtering on content fields requires `type`; without `type`, only system fields are allowed. The filter runs before search picks its candidates, so excluded documents do not crowd out matches.

## Field selection (`select`)

`select` controls the exact response shape across `resolve`, `entries`, `tree`, `singletons`, and `search`:

```text
select=heading,summary,hero:card,authors{name,photo},sections{...hero{headline},...faq{items}}
```

- `*` selects all own fields (the default when `select` is omitted).
- `sys` returns system metadata only.
- Request named image presets on asset fields with colons (`hero:card:wide`), adding a `presets` map to the asset stub.
- When `select` names fields instead of `*`, unselected fields are dropped before the response. The response shape is unchanged.

### References and components

- **References:** unselected references return compact **stubs** (`id`, `type`, `sys.title`, `sys.url`, `sys.locale`). Expand them inline with curly braces (`authors{name}`), up to 3 levels deep.
- **Locale resolution:** references, links, assets, shared components, and breadcrumbs resolve in the requested locale's [reading chain](/docs/topics/localization) (its fallback chain plus each fallback's own chain), even when the outer document came from a fallback locale. Each target uses its first live document in that chain for `sys.title`, `sys.url`, `sys.locale`, and expanded fields, while the outer document keeps the locale it was served from. If the reader cannot access that first document, the target is omitted (`null` for an optional reference).
- **Components and fragments:** embedded and shared components resolve inline automatically. Narrow polymorphic component lists or multi-type queries with `...typeKey{…}` fragments (`sections{...hero{headline}}` or `...post{heading}`).
- **Wildcards inside components and rich text:** `*` keeps unnamed component types whole (`sections{*,...hero{headline}}` returns every section, with only `headline` for `hero` components). Rich text with embedded components takes the same fragments (`body{...factBox{source{name}}}`), returning the document whole with each embedded component filtered by the fragment.
- **Shared component limits:** nested shared components resolve breadth-first (outer levels first) up to 5 levels deep, up to 1,000 components or 4,000,000 JSON characters per entry. Components beyond those limits are returned as stored (`{ key, type, ref }`), without `sys` or `fields`. In rich text the stored form is the component node whose `attrs` carry `key`, `componentType` and `ref`.

### Computed values and multi-type reads

- **Computed values:** select a computed value by its key to return its stored published value. Computed values do not inherit the visibility of their input fields, but can have a `[Visibility]` of their own. When stored, selecting a computed value reads it without reading its inputs.
- **Unknown entry types:** when the entry type is only known after reading (`resolve` by path or URL, or `GET /entries/{id}`), `select` is checked against every candidate type. Fields missing from the found entry's type are omitted, and a field absent from all candidate types returns `badSelect`. A catch-all route can therefore select `heading,author{name}` regardless of which page it resolves to.

## Trees, singletons, routes, and feed

### Trees

`GET /api/query/v1/sites/main/tree?root=<id>&depth=2` traverses the page tree depth-first in sibling sort order. It returns `{ "items": [ … ], "next": … }`, where each entry includes `depth`, `hasChildren`, and `sys.parent`. `depth` accepts 0–64 (default all levels). `meta.treeVersion` changes whenever the locale's tree structure changes. The JavaScript client's `cms.tree` pages through the response and assembles a nested tree structure.

### Singletons

`GET /api/query/v1/sites/main/singletons/{type}` returns the site's singleton entry. Pass `?key=main` for keyed singletons such as navigation menus.

### Routes

`GET /api/query/v1/sites/main/routes` lists every canonical route with `lastModified` and locale alternates, paged by cursor, for sitemaps and static generation.

### Change feed

`GET /api/query/v1/feed?site=main&since=<cursor>` streams published `upsert` and `remove` events since the last cursor. A `remove` event is emitted only for locales where the entry was previously published, and only to a reader who could read it when it was last live. If the host cannot determine that (for example, for an unknown type or unreadable entry parts), it keeps the `remove` event.

Pass `since=latest` to start at the current end of the log instead of draining its history on a first build. The response is `{ "items": [], "next": "<cursor>", "more": false }`, where `next` points past the last committed transaction and before any transaction still in flight. This works on read-only hosts, including site-only hosts.

> **Note: A cursor from before a reset returns badCursor**
>
> A cursor read before a test environment reset, or before the database was restored on another PostgreSQL server, returns `badCursor` so consumers perform a full resync.

## Search

`GET /api/query/v1/search?site=main&q=changesets&snippet=true` searches published content in a single locale without fallback. It returns `{ "items": [ … ], "next": … }` ranked best match first, plus `total` and `totalKind` when `count=exact` is asked for.

| Parameter | Description |
| --- | --- |
| `q` | Web-search query (words, `"phrases"`, `or`, `-word`; 1–256 characters) over entry titles, `[Searchable]` fields, and the titles of their searchable references. |
| `prefix` | Full-text only. Pass `prefix=true` for search-as-you-type prefix matching on the last term, when `q` does not end in a space or quote, the term has at least two letters or digits, and it is outside a phrase and not a `-word` or `or` term. |
| `type` | Restrict results to one or more comma-separated content types. |
| `where` | Filter using [listing `where` syntax](/docs/ref/query-api#filtering-where), such as `where[ancestor]=<id>` or `where[publishedOn][gte]=2026-01-01`. |
| `offset` | Skip this many hits, from `0` to `Aronia:Query:MaxOffset` (`10000` by default). Not with `cursor`. The rules are the [listing's](/docs/ref/query-api#paging). |
| `count` | Pass `count=exact` to include `total` and `totalKind` (adds a count query). |
| `mode` | `fts` (default), `semantic`, or `hybrid` (reciprocal-rank fusion of full-text and vector similarity). `semantic` and `hybrid` need [`AddVectorSearch()`](/docs/how-to/semantic-search) in `Aronia.Search.Vector`, PostgreSQL with pgvector, an embedding provider, model, and dimensions. Without the package or a ready index they return `notSupported`. Only exhausted query-embedding budgets on a ready vector host fall back to `fts` (`Aronia-Search-Fallback: fts`). |
| `snippet` | Pass `snippet=true` to attach `meta.snippet` to each item: `{ "text", "matches": [{ "start", "end" }] }` (UTF-16 offsets), plus `section` only when the match is in a rich-text field with a heading above it; `meta.snippet` is `null` when the hit has no snippet. |

With `count=exact`, `total` is the number of hits a reader can page through and `totalKind` says how complete it is:

- `exact`: every match is counted.
- `moreThan`: there are more matches than `total` (full text ranks at most the newest 1,000), so write "more than 1 000 results".
- `ranked`: `total` is how many documents were ranked, not how many match. Semantic and hybrid search use this (at most `Candidates`, 200, or 1,200 for hybrid's fused lists).

An offset past the ranked hits returns `items: []`, `next: null` and the real total when asked. When a search falls back to full text (`searchFallback`) or exact ranking times out (`searchApproximate`), an offset page can repeat or miss hits from the page before; follow `next` to avoid that. `count` is allowed with `cursor` and returns the same total on every page.

### What gets indexed

- **Entry and nested fields:** entry titles (weight A) and `[Searchable]` fields are indexed, including fields inside embedded components, plain objects at any depth, and rich text.
- **Component boundaries:** rich text stops at embedded components, so a component's rich text is searched only through its own `[Searchable]` fields. Shared components are not followed.
- **Visibility and permissions:** fields with a `[Visibility]`, nested fields inside a component or plain object that ask for a permission, and anything nested below them are excluded. An entry's own `[Searchable]` field that asks for an edit permission is still indexed.
- **Personal data:** full-text indexing and Query API reads index searchable personal fields (`personal: true`), so the entry can be found and personal values can appear in snippets. The vector indexer uses `personal: false`, so personal fields (and a title that is a personal field's text) are never embedded or sent to an embedding provider, and only the full-text side of `hybrid` can find an entry by personal text. Withholding applies to authoring `entries.search`, not to the Query API.
- **Size limit:** nested components and plain objects contribute at most 100,000 characters per entry, cut in document order.

#### Reference titles

- **What is indexed:** A `[Searchable]` `Ref<T>` or `Refs<T>` indexes the target's published title one level deep in the reader's locale (following its fallback chain). Asset references are rejected at build time, shared components are not followed, and self-references are skipped. Each entry stores up to 1,000 referenced titles and 10,000 characters in document order. Referenced titles are excluded from snippets and embeddings: a match found only via a referenced title shows the start of the entry's own text without highlights, and hybrid search finds it through full-text matching.
- **Visibility:** A referenced title is indexed only when the referrer's effective visibility is at least as restrictive as the target's, so restricted targets are omitted for all readers (including members). A newly restricted target can still match until the next indexer pass.
- **Keeping current:** Updating a target's title, first publishing, unpublishing, deleting, restoring, changing visibility, or moving an ancestor refreshes referencing entries (including drafts). Moving a target without changing its title does not rewrite referrers.

### Filtering, ranking, and snippets

A `where` filter applies before candidates are ranked in both full-text search (including `prefix=true`) and semantic search, so excluded documents do not push matches past the 1,000 full-text candidates or the nearest vector candidates. Content fields in `where` must be `[Filterable]` in every searched type.

Vector search ranks at most `Candidates` documents (200 by default), each by its nearest matching chunk. When its approximate scan is short, the host ranks every matching document by its nearest matching chunk instead, within `Aronia:Query:ExactSearchTimeout`.

- **Visibility and cursors:** filtering on a field the reader cannot see returns `fieldHidden`, and filtering on a field with a [visibility](/docs/topics/visibility) marks the response `private`. The filter is part of the cursor, so changing it invalidates the cursor.
- **Snippet sections:** a nested rich-text field's `section` names its nearest heading, and a component embedded in rich text inherits the heading above it when its own field has none.

## Counts by a field

`GET /api/query/v1/entries/counts?site=main&type=post&by=tags` returns how many entries have each value of one field, such as for a tag cloud or a category menu with counts:

```json
{
  "items": [
    { "value": { "id": "0195…", "type": "tag", "sys": { "title": "Hiking", "url": "/tags/hiking", "locale": "en" } }, "count": 12 }
  ],
  "more": false
}
```

- It counts what `GET /entries` lists for the same `site`, `type` (required), `locale`, and `where`. An entry counts once for each of its values, and one without a value isn't counted.
- `by` (required) is one `[Filterable]` reference, reference list, list, enum, or boolean, of the same kind in every queried type. Other fields return `400` with reason `notFilterable`.
- A reference's value is a stub of its target. A target that isn't live, or that the reader cannot read, is omitted.
- The largest counts come first. `limit` returns between 1 and 500 (default 50), and `more` indicates whether values were omitted. There are no further pages.

> **Tip: Counts read every matching entry**
>
> Keep counts behind a cache on large types. On a type with a hundred thousand entries, an uncached count reads every matching entry.

## Batching

`batch` executes up to 10 named sub-queries (`resolve`, `resolveUrl`, `entries`, `counts`, `entry`, `tree`, `singleton`, `routes`, or `search`) in a single round trip with shared reference expansion:

```http
GET /api/query/v1/batch?q={"menu":{"singleton":{"key":"main","site":"main","type":"menu"}},"page":{"resolve":{"path":"/","site":"main"}}}
```

Send canonical JSON (sorted object keys, no extra whitespace) on `GET /api/query/v1/batch?q=…` so identical batches share CDN cache entries. For batches too large for a URL, send `POST /api/query/v1/batch` with the JSON body (not cached by shared caches). Each key in the response holds its sub-query result or its own problem object; one failing sub-query does not fail the batch.

`resolveUrl` (`{"page":{"resolveUrl":{"url":"https://www.example.com/blog"}}}`, with no `site`) resolves an absolute URL as `GET /resolve?url=` does. A batch of one also sends any query too long for a URL, and its item matches what the single endpoint would have returned. `@aronia-cms/client` does this automatically when a query's URL exceeds `batchGetLimit` (4,000 characters by default). Because shared caches do not cache `POST` requests, keep queries meant for CDN caching under that limit.

## Assets and image transforms

`GET /api/query/v1/assets/{id}/{name}` (and `HEAD`) streams published asset files with range requests, `X-Content-Type-Options: nosniff`, `Content-Security-Policy: sandbox`, and `Cache-Control: immutable` when `v` matches the current blob's SHA-256 prefix.

Unsigned image transforms allow a named `preset` (with optional `w` bucket and `fmt` from the preset's formats) or a configured width bucket `w` (with `fmt=avif`, `webp`, or `jpeg`) and `dpr` up to `2`, never enlarging the source. When the AVIF encoding budget is full, WebP is served with `Aronia-Transform-Fallback: webp`.

[Signed transforms](/docs/how-to/signed-image-urls) (`sig`, created server-side) enable arbitrary `h`, `fit` (`cover`, `contain`, `fill`, `inside`), `fmt=png`, `q` (1–100), `dpr=3`, and focal-point overrides (`fp=x,y`).

Restricted assets (an asset whose own visibility is not public) are served only on a URL carrying the short-lived `access` signature, with `private, max-age=<time left on the grant>`. The grant runs to the end of the next hour.

Inspect the active rules at `GET /api/query/v1/media/policy`. In preview sessions, asset URLs include a scoped `preview` grant so unpublished uploads render privately (`private, no-store`) while the preview token is active.

## Preview endpoints

`GET /api/query/v1/preview` (with `Authorization: Bearer arp_...`) validates a preview token and returns `private, no-store` with the token's metadata: its site, changeset stack, whether shared drafts are included, `published` (whether it reads currently published content), `versions` (the published changeset and side it compares, or `null`), `cursor` (an opaque stream position at the time of the check), expiration time, and admin origin. Content reads through a token whose version overlay was built for an outdated model return `conflict`/`previewOutdated`; `GET /preview` itself still returns the token's metadata. Create a new token to rebuild the overlay.

`GET /api/query/v1/preview/stream` streams Server-Sent Events (`ready`, `change`, `expired`) whenever shared drafts, publishing, or a changeset in the stack changes. Both `ready` and `change` carry the `position` of the latest event. Pass `?since=<cursor>` from the page render to receive `changed: true` in `ready` if the page missed an update. Each event's `id` is also a cursor, so a reconnecting `EventSource` resumes via `Last-Event-ID` (which takes precedence over `since`). Cursors are at most 1,000 characters; longer or invalid values return `usage`/`badCursor`.

> **Warning: Do not compare preview stream positions numerically**
>
> A write can commit after one with a higher position, so a higher position does not mean a later write.

### Stega and empty-field hints

Sending `Aronia-Stega: 1` alongside a preview token embeds invisible stega field addresses into text values for click-to-edit in the admin preview. See [Stega marks](/docs/topics/preview#stega-marks) for where marks are kept.

Sending `Aronia-Hints: 1` alongside a preview token adds `sys.hints` to each shaped entry document. It is keyed `{entryId}:{path}` (no locale; a shared component uses its own entry and a path from its root) with `{ "label", "placeholder", "kind" }` (`text`, `richText`, `asset`, or `components`) for each selected field that is empty, readable by the reader, not `[Hidden]`, `[ReadOnly]`, or `[Retired]`, and declares a placeholder in `[Display]` or a labels file.

- Only preview reads with a preview token carry hints. Published reads, read and visitor tokens, and GraphQL ignore the header.
- Withheld fields (by visibility, or unknown to an older applied model) are absent from `sys.hints` and never reported as empty.
- The response includes `Aronia-Hints: on` and adds `Aronia-Hints` to `Vary`. Published documents, ETags, and cache tags are unchanged.
- For what counts as empty and how labels and placeholders are chosen, see [Placeholders in empty fields](/docs/how-to/field-placeholders).

## Caching and limits

Public engine reads include a strong `ETag` (`If-None-Match` returns `304`), `Cache-Control`, `Vary: Authorization`, and `Aronia-Schema` (the applied manifest hash). Preview responses are always `private, no-store`. Successful engine reads emit cache tags in the configured header (`Cache-Tag` by default, when there are any) and in `meta.cacheTags`. See [Cache headers and tags](/docs/ref/cache-headers) for the headers of every handler, the tag list, the tag budget, and the tag header setting.

### Request limits

All settings and their defaults are listed in [Configuration options](/docs/ref/configuration). Query statements enforce a default 5-second timeout (`Aronia:Query:StatementTimeout`), at most 1,000 `where` terms (`Aronia:Query:MaxWhereTerms`), and a 64 KiB POST body limit (`Aronia:Query:MaxRequestBytes`).

Expanded references and shared components in one response can total at most 16,000,000 JSON characters (`Aronia:Query:MaxExpandedSize`). That limit is shared across a listing's items, a batch's sub-queries, or a GraphQL operation's root fields; exceeding it fails the entire response with `tooComplex`. For scale, 500 articles with expanded authors, tags, and linked article summaries total about 4 million characters.

See [Headless front ends](/docs/topics/headless) for how adapters purge pages by tag on publish.

### Cost budget

Aronia estimates request cost before reading any data and refuses requests over `Aronia:Query:CostBudget` (default `20000`) with `usage`/`tooComplex`. The error message shows the cost of each part. The budget applies to a single read, an entire batch (none of the queries run if the batch exceeds it), and an entire GraphQL operation:

| What | Cost |
| --- | --- |
| Entries a query may return | 1 each: the `limit` of a listing, search, or tree, or the default page size when none is given. |
| `offset` | One tenth of the offset, rounded down: `10 000` costs `1 000`. |
| A single read (`resolve`, `entry`, `singleton`) | 1 each. |
| A batch `routes` sub-query | Its `limit`, or the default page size when none is given. |
| What each entry expands | The expanded entry's own cost for each reference, link, asset, list-valued plain object, or component field, times 10 in a list. Stubs cost nothing. |
| A count (`counts`, `count=exact`, or GraphQL's `totalCount`) | 2,000. `counts` also costs the number of values it may return. |
| A search | 1,000. A search's `count=exact` adds 1,000; its `offset` costs nothing. |
| A page of a tree | 500\. |

To bring a request under the budget, lower `limit`, expand fewer lists, or move counts to a request of their own.

### Restricted content

To read members-only entries or `[Visibility]`\-restricted fields, pass a read token (`arr_…`) carrying the visitor's groups (or send `Aronia-Visitor-Groups` when authenticated as a front end). Hidden fields are omitted from responses. Restricted responses are sent as `private` instead of being publicly cached. A listing or count whose `where`, `sort`, or `by` uses a field with a visibility is `private` for an admitted reader, even when the response returns only public fields, because the result depends on a value not every reader gets. See [Members-only content](/docs/topics/visibility).

### Rate limits

Default rate limits per minute (`Aronia:RateLimits`):

| Endpoint | Per actor | Per network |
| --- | --- | --- |
| Query API | 6,000 | 3,000 |
| GraphQL | 3,000 | 1,200 |
| Search | 300 | 30 |

The Search limit counts only uncached query embeddings for semantic and hybrid search; when it is exhausted, search falls back to `fts` with `Aronia-Search-Fallback: fts` instead of returning `429`. Full-text searches count under the Query API limit. Exceeded Query API and GraphQL limits return `429` `rate_limited`/`tooManyRequests` with `Retry-After`.

Source: https://getaronia.com/docs/ref/query-api
