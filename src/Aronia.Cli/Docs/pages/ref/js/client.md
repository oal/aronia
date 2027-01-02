# Client, React and shared packages

Exports, options, and defaults for @aronia-cms/client, richtext, preview, react, and testing.

> **At a glance**
>
> Framework-agnostic JavaScript packages covering the Query and Authoring API clients, rich text, preview, React components, Playwright fixtures, and the `aronia` CLI launcher.
>
> - Keep `@aronia-cms/client` on the server so read tokens never reach a browser, and pass the `schema` from `dotnet aronia codegen` to type `select` queries.
> - Queries over `batchGetLimit` (4,000 characters) switch to a single-item `POST` batch. Failed reads throw [`AroniaError`](/docs/ref/js/client#errors) or `RestrictedError`.
> - In admin preview, strip stega marks with `stegaClean` before comparing text, slicing strings, or placing values in URLs or attributes ([Stega](/docs/ref/js/client#stega)).
> - The [page cache](/docs/ref/js/client#page-cache) stores responses in memory keyed by URL and indexed by cache tag. See [Caching](/docs/topics/caching) for how it fits alongside host caching and a CDN.
> - Use `@aronia-cms/testing` for Playwright fixtures and `aronia-cms` to run the CLI without .NET.

The core JavaScript packages provide the Query API and Authoring API clients, rich text, preview, React components, testing helpers, and the `aronia` CLI launcher. Use them directly in a framework without an adapter, or through [@aronia-cms/astro](/docs/ref/js/astro) or [@aronia-cms/tanstack-start](/docs/ref/js/tanstack-start). See [JavaScript packages](/docs/ref/js) for an overview.

## `@aronia-cms/client`

```sh
npm install @aronia-cms/client @aronia-cms/richtext
```

[`dotnet aronia codegen`](/docs/ref/cli) writes `aronia.gen.ts`. It generates a fields interface and entry or component type for each content type, the page and entry unions (`PageType`, `EntryType`, `TypeKey`), the `Schema` type that parameterizes the client, and the runtime `schema` constant used to compile typed `select` queries.

After `TypeKey`, the generated module declares three component unions:

- `AnyComponent`: every component type, including the built-in `menuItem`.
- `AnyStandaloneComponent`: component types that can also exist as entries, such as shared components.
- `AnyEmbeddedComponent`: component types that exist only inside entries.

Retired component types stay in these unions while the host still serves them. Use `ComponentViews<AnyComponent>` for a shared view registry covering every component type, or `Exclude<AnyComponent, { type: "menuItem" }>` to omit the built-in menu item.

These generated type names are reserved and cannot be used as content type names (refused with `nameCollision`): `Schema`, `PageType`, `EntryType`, `TypeKey`, `AnyComponent`, `AnyStandaloneComponent`, `AnyEmbeddedComponent`, `SiteId`, `Locale`, `ResolveResult`, `Aronia`, and `AroniaRichText`, plus the runtime constants `schema` and `manifestHash`. TypeScript reserved words (such as `class`) are also refused with `nameCollision`. Declared names (`...Fields`, `...Entry`, types, and plain objects) must be unique, while property names and enum members may be reserved words.

In the runtime `schema`, every image preset includes `width` and `height` typed as `number | null` (`null` when the model omits that dimension), so width-only and height-only presets type-check.

```ts
import { aroniaUrl, createClient } from "@aronia-cms/client";
import { schema, type Schema } from "./aronia.gen";

export const cms = createClient<Schema>({
  baseUrl: aroniaUrl("http://localhost:5180"),
  schema,
  token: process.env.ARONIA_READ_TOKEN,
});

const result = await cms.resolve("/about");
const articles = await cms.entries("article", { sort: ["-publishedAt"], limit: 10 });
```

`aroniaUrl(development)` returns `ARONIA_URL`. Under a development server and in Vitest, it falls back to the address you pass (`http://localhost:5180` by default). Anywhere else it throws when the variable is missing, so a deployment that omits it fails fast instead of looking for a local CMS. `cms.baseUrl` holds the resolved address.

> **Warning: A read token must never reach a browser**
>
> The client is server-side code. Keep the read token on the server, or anyone who sees it can read with its visibility groups.

### `createClient` options

```ts
function createClient<S extends SchemaShape, const TSite extends SiteOf<S> = SiteOf<S>>(
  options: ClientOptions<S, TSite>,
): AroniaClient<S, [TSite] extends [never] ? string : SiteLocaleOf<S, TSite>>;
```

Entry, route, and breadcrumb locales are typed from the schema's sites. Call `forSite(site)` to bind a client to one site and narrow those locale types to that site's locales, or pass the site name as `createClient`'s second type argument alongside the `site` option.

| Option | Default | What it does |
| --- | --- | --- |
| `baseUrl` | (required) | The host's base URL, such as `https://cms.example.com`. Without one, `createClient` throws a `TypeError`. |
| `site` | The schema's only site, when `schema` is given | Default site for queries that do not specify one (`cms.siteId`). Without it and without a single-site `schema`, a query without a site throws a `TypeError` pointing to `forSite`. Omit this option in an app that serves [several sites](/docs/topics/sites) so the adapters select each request's site. |
| `token` | none | A read token (`arr_...`). Optional for a public site. |
| `visitor` | none | Visitor context for reads. Pass `{ groups: [...] }` for a signed-in visitor or `null` for a signed-out visitor. Sent as `Aronia-Visitor-Groups` only when `token` is set. When omitted, the token reads with all its groups. Invalid group names (`public`, `signedIn`, or containing a comma or space) throw a `TypeError`. |
| `schema` | none | The generated `schema` constant. A typed `select` needs it. Without it, a `select` throws a `TypeError`. |
| `fetch` | The global `fetch` | A `fetch` implementation. |
| `timeoutMs` | `10000` | Timeout of each attempt in milliseconds. Timeouts are not retried, including in static builds or the Astro content layer loader. |
| `retries` | `1` | Number of retries for a `GET` after a network failure (refused or dropped connection, not a timeout) or a `502`, `503`, or `504`, waiting 100 ms, then 200 ms, and so on, within `deadlineMs`. `POST` requests are never retried. |
| `deadlineMs` | none | Maximum total time in milliseconds for a read across attempts, retries, and body reads. Exceeding it throws `DeadlineError` (`unavailable`/`deadline`, status `0`). `0` disables the limit (capped at \~24.8 days). Adapters set a 10,000 ms per-request deadline. `site()`/`sites()` refreshes fall back to a cached answer within 24 hours. `feed()` is exempt. |
| `headers` | `{}` | Extra request headers. |
| `cacheTagHeader` | `Cache-Tag` | Response header carrying cache tags (`Aronia:Cache:TagHeader`, either `Cache-Tag` or `Surrogate-Key` for Fastly). Tags are also read from `meta.cacheTags`. |
| `batchGetLimit` | `4000` | Longest URL sent as a `GET`. A longer query is sent as a `POST` batch of one, which returns the same response but is not cached by shared caches or retried. |
| `documents` | none | The trusted documents `dotnet aronia codegen --graphql-documents` writes (`documents` from `aronia.documents.gen.ts`), for `graphql`. |
| `trustedDocuments` | `true` when `NODE_ENV` is `production` | Whether `graphql` sends a document by its trusted-document ID (`GET /graphql?id=`) or as text. |

Identical `GET` requests in flight at the same time share one request, unless a caller passes its own `signal`. Under `deadlineMs`, reads started after the deadline fail immediately without starting.

### Reading

Every method accepts query options alongside request options (`signal`, `token` for a single request such as a preview token, `visitor`, and `deadlineMs` for the maximum duration in milliseconds from now). Omitted options use the Query API defaults.

| Method | Returns | Notes |
| --- | --- | --- |
| `resolve(path, { site, locale, select })` | `{ kind: "entry", entry, route, breadcrumbs }`, `{ kind: "redirect", location, status, locale }`, or `{ kind: "gone", locale }` | Resolves what is published at a path. Redirects are returned rather than followed, and gone paths (`410`) return `gone` so the front end can answer `410` with its not-found page. Missing paths throw `AroniaError` with code `not_found`. `locale` is required on a host-per-locale site. |
| `resolveUrl(url, { select })` | The same | Resolves a full URL and picks the site by hostname. An unknown host throws `not_found` with reason `host`. |
| `entries(type, { site, locale, where, sort, limit, offset, cursor, select, count })` | `{ items, next, total? }` | Lists one type, or several in one sort and cursor (`["article", "news"]`). `where` and `sort` accept `[Filterable]`, `[Sortable]`, and system fields. `sort` takes up to four keys (`-` for descending), with titles and `[Sortable]` text in [language order](/docs/ref/query-api). `limit` is 1 to 500 (default 50). `count: "exact"` adds `total`. |
| `counts(type, by, { site, locale, where, limit })` | `{ items, more }` | Counts entries per value of one `[Filterable]` field, largest first, such as `cms.counts("post", "tags")`. Each item is `{ value, count }`. A reference value is a stub with its title and URL. |
| `entry(id, { site, type, locale, select })` | The entry | Passing `type` types the result and the selection. |
| `singleton(type, { site, key, locale, select })` | The entry | A site's singleton of a type, or a keyed singleton (such as a menu) with `key`. |
| `tree({ site, root, depth, locale, select, maxNodes, pageSize })` | `{ root, truncated }` | The navigation tree, paged through and nested. Each node has `depth`, `hasChildren`, and `children`. Stops at `maxNodes` pages (default 10,000) with `truncated: true`. `pageSize` (1 to 500, default 500) sets how many pages each request fetches. If the tree changes during paging, it restarts once. |
| `routes({ site, locale, limit, cursor })` | `{ items, next }` | Every canonical route with its alternates and last change, for sitemaps and static builds. |
| `search(q, { site, type, locale, where, select, limit, offset, cursor, snippet, prefix, count })` | `{ items, next, total?, totalKind? }` | Full-text search, best match first, filtered by a listing's `where`. `offset` skips hits for numbered pages (not with `cursor`), and `count: "exact"` adds `total` and `totalKind` (`"exact"`, `"moreThan"`, or `"ranked"`). `snippet: true` adds `meta.snippet` to each item. `prefix: true` matches the start of the last word for search as you type. |
| `feed({ site, since, limit })` | `{ items, next, more }` | The change feed since a cursor, or pass `since: "latest"` to start at the current end of the log. Never cached and cannot be batched. |
| `site(id?)` | The site | Its locales, URL strategy, `origin`, per-locale `origins`, and `indexable`. Cached 60 seconds per client, site, and token, or answered from a cached `sites()` response. On a network error, `5xx`, or `429`, the last response is reused for up to 24 hours. |
| `sites()` | `{ items }` | The served sites the request can read, cached the same way. |
| `batch(queries)` | Each name's result or problem, and `meta.cacheTags` | Up to 10 named queries from `q` in one round trip. A failed sub-query returns its problem. Test it with `isProblem`, or call `unwrap` to throw. |
| `graphql(document, variables?, options?)` | `{ data, errors, cacheTags }` | See [GraphQL](/docs/ref/js/client#graphql). |
| `pages(query)` | `AsyncIterable` of pages | Every page of a paged query (`entries`, `search`, `routes`, `tree`), following `next`. For `entries` and `search`, it drops `offset` once it sets `cursor` for the next page. |

For `entries` and `search`, `offset` skips that many results, up to `Aronia:Query:MaxOffset` (10,000 by default), and cannot be combined with `cursor`. `count: "exact"` counts every match (for search, capped at the 1,000 ranked hits and described by `totalKind`), ignoring `offset`.

The [Query API reference](/docs/ref/query-api) describes the parameters, `select`, and `where` in full. A typed `select` is an object of `true` and nested selections, compiled to the compact syntax with sorted keys so equal selections produce equal URLs:

```ts
const posts = await cms.entries("post", {
  where: { publishedOn: { gte: "2027-01-01" } },
  sort: ["-publishedOn"],
  select: { heading: true, hero: { preset: ["card"] }, authors: { name: true } },
});
```

`"*": true` keeps unnamed fields, `sys: true` adds a referenced entry's system fields, `"...post": { ... }` selects per type when a query returns several types, and an asset field takes `preset` with image preset names. Without `select`, an entry comes back whole and references come back as stubs.

### Query descriptors

`cms.q` builds the same queries without sending them, and `cms.run(query, options?)` sends one. Use them for batches and `pages`:

```ts
const { menu, page } = await cms.batch({
  menu: cms.q.singleton("menu", { key: "main" }),
  page: cms.q.resolve("/about"),
});

for await (const page of cms.pages(cms.q.entries("post", { limit: 100 }))) {
  // page.items
}
```

`q` includes every reading method except `tree`'s full walk. `q.tree` fetches one page of the walk with `limit` and `cursor`. Call `nestTree(items)` to nest items from a walk you paged through yourself.

### GraphQL

```ts
graphql<TResult, TVariables>(
  document: GraphQLDocument<TResult, TVariables>,
  variables?: TVariables,
  options?: GraphQLRequestOptions, // RequestOptions and `trusted`
): Promise<GraphQLResult<TResult>>;
```

`document` is a typed document from gql.tada or GraphQL Codegen, a parsed document, or query text. `variables` is required when the document declares a required variable.

With `trustedDocuments` enabled, the client looks up the document's ID in `documents` by operation name and sends the ID. If the host does not recognize the ID, the client retries once by sending the query text, which a development host runs and a production host refuses. If the `documents` module is stale (its text for an operation differs from the passed document), a trusted call throws a `TypeError`, while an ad-hoc text call warns once.

A client bound to a site (`forSite`, or `site` in `createClient`) fills in a `$site` variable when the operation declares it and the call omits it. An explicit value, including `null`, is kept. Declare `$site` and pass it to the root fields (`entry(id: $id, site: $site)`) so a document follows the request's site.

A root field's problem is in `errors` with that field `null` in `data`. A request that runs nothing (an invalid document, a refused token, or a refused ad-hoc document) throws `AroniaError`, and a restricted read throws `RestrictedError`, matching REST.

See [Trusted documents](/docs/ref/graphql) for registering documents with the host.

### Scoped clients

Each method returns a new client with the same configuration, sharing in-flight requests and cached `site()` responses:

| Method | What it does |
| --- | --- |
| `withTags(collector)` | Reports every response's cache tags to `collector`, including failed responses. `createTagCollector()` creates a collector that keeps de-duplicated tags in `tags`. |
| `withToken(token)` | Sends `token` instead of the configured token, such as the request's preview token (`arp_...`). |
| `withStega(on)` | Requests stega marks (`Aronia-Stega: 1`) when `on`. Only preview reads are marked, and the header is sent only with a token. Adapters enable it in the admin preview. |
| `withHints(on)` | Requests field hints (`Aronia-Hints: 1`) when `on`. Preview entry documents include `sys.hints` for empty fields that declare a placeholder. Only preview reads receive them, and the header is sent only with a token. Adapters enable it in preview. |
| `withVisitor(visitor)` | Reads for a visitor. Pass `{ groups }` for a signed-in visitor, `null` for a signed-out visitor (public content only), or `undefined` to use the token's groups. |
| `withDeadline(deadline)` | Shares one absolute deadline (`Date.now() + ms`, or `null`/`0` to remove it) across this client and derived clients. Past-deadline reads fail immediately with `DeadlineError` (`unavailable`/`deadline`). Abandoned shared reads continue for other callers while new callers start fresh reads. Preserves token, visitor, stega, and tag collector. |
| `forSite(site)` | Reads `site` in every query that names none, passes it to a GraphQL document's `$site`, and narrows the client's entry, route, and breadcrumb locale types to `site`'s locales. Keeps the token, visitor, stega, and tag collector. Throws a `TypeError` if `site` is not in the schema. Adapters bind each request's client this way. |

`client.forgetReads()` clears this client's in-flight `GET` requests and marks its cached `site()` and `sites()` answers stale, so subsequent callers start fresh reads instead of joining old ones. The last good `site()` answer stays as the fallback if a refresh fails or times out. The exported `forgetReads()` does the same for every client created by `createClient`. In a runtime without `WeakRef` or `FinalizationRegistry`, the exported function cannot reach the client, so call `client.forgetReads()` directly. Callers already waiting keep their answers.

`siteId` returns the site the client reads, using `createClient`'s `site`, the site bound by `forSite`, or the schema's only site. It is `null` on a multi-site schema when no site is set.

### Errors

Every failed read throws an `AroniaError`. Its properties mirror the [problem](/docs/topics/apis) fields:

| Property | What it holds |
| --- | --- |
| `status` | The HTTP status, or `0` when the host was not reached. |
| `code` | `usage`, `unauthenticated`, `refused`, `not_found`, `conflict`, `validation`, `needs_confirmation`, `rate_limited`, `unavailable`, or `internal`. |
| `reason`, `title`, `detail`, `hint`, `fix` | The problem's own members. |
| `fieldErrors` | The problem's `errors`, each with a JSON Pointer, a code, and a message. |
| `traceId` | The host's trace ID, or `null`. |
| `extensions` | Members beyond the documented ones (`stepUp`, `approvalPath`, `contentHash`). |
| `cacheTags` | The failed response's cache tags. A `resolve` miss is tagged `r:{site}:{locale}`, so a 404 page can be purged when the page appears. |

#### Error codes and restricted reads

- A network failure has code `unavailable` and reason `unreachable`. A timeout of one attempt has code `unavailable` and reason `timeout` and is not retried. A timeout while reading the body is reported the same way.
- A read that exceeds its total deadline (`deadlineMs` or `withDeadline`) throws a `DeadlineError` subclass with code `unavailable`, reason `deadline`, and status `0`.
- A `2xx` response whose body is not JSON has code `internal` and reason `badResponse`. An error status whose body is not JSON (such as a proxy error page) gets the code for its status, such as `unavailable` for `502`, `503`, or `504`, with no reason.
- A read of live content the reader cannot access throws a `RestrictedError` subclass. It adds `visibility` (what admits a reader) and `signedIn`, where `false` means prompt the visitor to sign in (`401`) and `true` means access is denied (`403`).
- Calls the client can refuse before sending (no site, a `select` without the schema, an unknown field, or a batch of more than 10) throw a `TypeError`.

Test for these errors with `isAroniaError(error, code?)`, `isRestrictedError(error)`, and `isDeadlineError(error)`.

#### Additional exports

- Runtime values: `buildRequest`, `buildUrl`, `toBatchEntry`, `visitorHeader`, `forgetReads`, `compileSelect`, `canonicalJson`, `documentId`, `documentText`, `operationNameOf`, `resolveDocument`, `sameDocument`, `codeForStatus`, `problemError`, `toProblem`, `isDevelopment`, `ARONIA_URL_MISSING`, `checkedFrameAncestors`, `contentSecurityPolicy`, `localImages`, `policyDirectives`, `secureHeaders`, `withImagesFrom`, `isProbeHost`, `uncachedError`, `QUERY_API_PATH`, `MAX_BATCH`, `DEFAULT_TREE_NODES`, `DEFAULT_DEADLINE_MS`, `DeadlineError`, `isDeadlineError`, `ENTRY_HEADER`, `ORIGIN_HEADER`, `SITE_HEADER`, `applyCacheLimit`, `cacheLifetimeSeconds`, `checkCacheLimit`, `createPageCacheLimit`, `LIMITED_HEADER`, `MAX_CACHE_LIMIT_SECONDS`, and `PAGE_CACHE_LIMIT_HEADER`.
- Client, GraphQL, SEO, media, webhook, and cache types: `BatchableKind`, `BatchEntry`, `BatchProblem`, `BatchResult`, `ClientOptions`, `CountsOptions`, `EntriesOptions`, `EntryOptions`, `FeedOptions`, `GraphQLRequestOptions`, `PageKeyOf`, `PagedKind`, `AroniaClient`, `Query`, `QueryArgs`, `QueryBuilder`, `QueryKind`, `RequestOptions`, `ResolveQueryOptions`, `ResolveUrlOptions`, `ResolveResultOf`, `RoutesOptions`, `SearchOptions`, `SingletonKeyOf`, `SingletonOptions`, `TagCollector`, `TreeOptions`, `TreeWalkOptions`, `Visitor`, `DocumentDecoration`, `DocumentNodeLike`, `GraphQLDocument`, `GraphQLError`, `GraphQLResult`, `ResolvedDocument`, `TrustedDocument`, `TrustedDocuments`, `VariablesArgument`, `JsonLdContext`, `JsonLdGraph`, `JsonLdIds`, `JsonLdInput`, `JsonLdNode`, `JsonLdOptions`, `JsonLdPieces`, `ContentSecurity`, `PolicyOptions`, `SecureHeadersOptions`, `AlternateLink`, `BaseOptions`, `CanonicalOptions`, `SiteOrigin`, `SitemapOptions`, `JsonValue`, `ProblemCode`, `ProblemDetails`, `ProblemError`, `ProblemFix`, `ImageFormat`, `ImageSource`, `ImageUrlOptions`, `NamedPreset`, `PictureImg`, `PictureOptions`, `PresetInfo`, `PresetsOf`, `ShareImage`, `MetaTag`, `OpenGraphOptions`, `ReplayGuard`, `RevalidatePayload`, `RevalidateHandlerOptions`, `VerifyOptions`, `TagCache`, `TagCacheHandleOptions`, `TagCacheOptions`, `PageCacheLimit`, and `PageCacheLimitOptions`.

#### Re-exported types

- Re-exported from `query.js`: `TypeKeyOf`, `FieldsOf`, `FiltersOf`, `SortsOf`, `PresetOf`, `SingletonsOf`, `LocaleOf`, `OrderedFilter`, `TextFilter`, `EqualityFilter`, `ListFilter`, `FieldFilter`, `SystemWhere`, `FiltersOfEvery`, `Where`, `CountableOf`, `CountedValue`, `SystemSortField`, `SortKey`, `FieldsSelect`, `EntrySelect`, `ComponentSelect`, `FieldSelect`, `TypeFragments`, `Select`, `SelectedFields`, `SelectedEntry`, `SelectedValue`, `Selected`, and `SelectInput`.
- Re-exported from `types.js` (entry, route, site, feed, search, tree, and draft types): `IsoDate`, `IsoTime`, `IsoInstant`, `GeoPoint`, `FocalPoint`, `AssetBlob`, `Alternates`, `PublishedSys`, `Entry`, `AnyEntry`, `EntryStub`, `RefStub`, `AssetStub`, `InternalLink`, `ExternalLink`, `Link`, `Keyed`, `Component`, `ResolvedRoute`, `ResolvedEntry`, `ResolvedRedirect`, `ResolvedGone`, `SchemaShape`, `PageEntry`, `EntryOf`, `SiteOf`, `SiteLocaleOf`, `LocaleOf`, `WithLocale`, `ResolveResult`, `SchemaFieldInfo`, `SchemaInfo`, `TreeItem`, `TreePage`, `TreeNode`, `Tree`, `Site`, `SiteList`, `RouteItem`, `RouteList`, `FeedItem`, `Feed`, `AuthoringSys`, `EditLease`, `ConflictMarker`, `DraftValue`, `DraftField`, `DraftFields`, `Draft`, `FieldPatch`, `EntryList`, `ValueCounts`, `SearchList`, `SearchHit`, `SearchSnippet`, `SnippetSection`, `WhereScalar`, and `WhereInput`.

### SEO, sitemaps, and structured data

These helpers make URLs absolute using an explicit `baseUrl`, or the site's origin for each URL's locale (`site`, from `cms.site()`).

| Function | What it returns |
| --- | --- |
| `canonicalUrl(page, { baseUrl, site, canonical })` | The canonical URL of a resolved page or entry, or `null` when it has no path. `canonical` replaces the page's own URL. Pass a query string (`?after=...` or `?page=2`) to append to the page's path, or pass a path or full URL. |
| `alternateLinks(entry, { baseUrl, site, xDefault })` | The `hreflang` links for the entry's own locale and every locale where it has a path, plus `x-default` when `xDefault` names one. |
| `openGraph(options)` | The Open Graph tags from `title`, `description`, `type`, `url`, `siteName`, `shareTitle`, `image` and `defaultImage`, in the order the head writes them. Empty values are omitted; `type` defaults to `website`; `shareTitle` falls back to `title`; a page image wins over `defaultImage`; all text is cleaned of stega marks. |
| `headShareImage(image, defaultImage, origin)` | The effective share image for a head: the page image, else `defaultImage`, made absolute on `origin` when one is set; `null` without an image or origin. |
| `sitemap(routes, { baseUrl, site, locale })` | A sitemaps.org XML sitemap with `xhtml:link` alternates. Requires absolute URLs and throws a `TypeError` without an origin. With a host per locale, `locale` keeps one origin's routes. |
| `routesByLocale(routes)` | Routes grouped by locale. |
| `robots(site, { sitemap, baseUrl, locale })` | A `robots.txt` that disallows everything when the site is not indexable, or allows everything otherwise. Includes a `Sitemap:` line when `sitemap` names one. |
| `jsonLd(page, options)` | One schema.org graph: `WebSite`, `organization` (string `url`/`logo`/`image` made absolute), `WebPage`, `BreadcrumbList`, `pieces`, then views' nodes from `componentPieces`. Template's first node is `mainEntityOfPage`; component nodes never are. Last breadcrumb is the entry's title (root `siteName` if set); `WebPage.name` is the page title. `null` without an absolute URL. |
| `jsonLdText(graph)` | The graph formatted for `<script type="application/ld+json">`, escaped so content cannot close the element. |
| `urlOf(target, { site, locale })` | The href of a reference stub, entry, internal link, or breadcrumb. Uses an absolute URL on another locale's origin when the site has a host per locale. |
| `redirectLocation(redirect, { site, locale })` | Target URL for a redirect returned by `resolve`, on the right origin. |
| `localeFromPath(path, site, { url })`, `localeFromHost(url, site)` | The locale of a path under the site's URL strategy, or of a request's host. |
| `siteOrigin(site, locale?)` | A locale's origin, or the site's origin if none is set for that locale. |

```ts
import { sitemap, type RouteItem } from "@aronia-cms/client";

const visitor = cms.withVisitor(null); // public pages only
const routes: RouteItem[] = [];
for await (const page of visitor.pages(visitor.q.routes())) routes.push(...page.items);
const xml = sitemap(routes, { site: await cms.site() });
```

### Images

The image helpers build URLs within the host's unsigned transform policy using a preset or width bucket, a format, and `dpr` up to 2. See [Media and image transforms](/docs/topics/media).

| Function | What it returns |
| --- | --- |
| `imageUrl(asset, { width, format, dpr, preset })` | The URL of a transform of an asset stub, the original file when the host does not transform its type, or `null` when it has no file. |
| `imageSrcSet(asset, { widths, format, preset, presetInfo })` | A `srcset` of width buckets for one format, where each entry uses the rendered file's actual width. Pass the preset's name as `preset` and the preset object as `presetInfo`. |
| `pictureOf(asset, { sizes, preset, widths, formats, alt, priority, loading })` | Data for building a `<picture>`, with `sources` (best format first) and `<img>` props (`srcset`, `sizes`, `width`, `height`, `loading`, `decoding`, `fetchpriority`, and focal point as `objectPosition`). A decorative asset defaults to empty `alt`, and an explicit `alt` wins. `transformable` is `false` for SVGs and other untransformable files, which render as a plain `<img>`. |
| `presetOf(schema, name)` | A named preset from the generated schema. An unknown name is a compile error. `width` and `height` are `number | null`, so a preset setting only one side works with `imageSize` and `pictureOf`. |
| `presetsOf(schema)` | Every preset in the generated schema by name, such as `const presets = presetsOf(schema)` followed by `<Image preset={presets.card} />`. An unknown name is a compile error. |
| `shareImageOf(asset, preset?)` | Returns `{ url, alt?, width?, height? } | null` for a page's share image (`TemplateHead.image`). Produces a JPEG or PNG transform, or `null` for an SVG, untransformable file, or preset allowing neither JPEG nor PNG. A decorative asset has no `alt`. |
| `srcSetWidths`, `imageSize`, `focalPosition`, `isTransformable` | Helpers used by `pictureOf`. `imageSize(asset, preset)` returns rendered dimensions according to the preset's `fit`. `srcSetWidths` returns width buckets to request (`w`). A rendered file can be narrower than its bucket for an `inside` preset or when the source image is smaller than the preset. |

With a preset, `shareImageOf` uses the preset's JPEG or PNG format and reports its rendered size. Without a preset, it picks the largest valid width bucket up to 1200, capped by the source width, and reports the matching size (computed the same way as `imageSize` and `pictureOf`).

`DEFAULT_WIDTHS` holds the default width buckets: 64, 128, 256, 384, 640, 750, 828, 1080, 1200, 1600, 1920, 2048, 2560, and 3840. `pictureOf` offers AVIF, WebP, then JPEG by default, limited to a preset's own formats.

### Navigation and search

- `nestTree(items)` nests the items of a tree walk under their parents, keeping sort order. It omits duplicate items and items whose parent has not been seen.
- `snippetParts(snippet)` splits a search snippet into runs of `{ text, match }`. Render them as text and wrap the matches in `<mark>`. Never render them as HTML.

### Revalidation webhooks

These helpers handle incoming [revalidation webhooks](/docs/topics/webhooks) and check Standard Webhooks signatures using Web Crypto:

| Function | What it does |
| --- | --- |
| `createRevalidateHandler({ secret, purge, toleranceSeconds, maxBodyBytes, replayGuard })` | Returns a `(request: Request) => Promise<Response>` with its own replay guard. |
| `handleRevalidate(request, options)` | Handles a single request. Returns `204` after `purge` runs, `401` when verification fails, `405` for methods other than `POST`, and `413` for a body over `maxBodyBytes` (default 256 KiB). With a `replayGuard` (`createReplayGuard()`), a message ID already purged within the window returns `204` without purging again. `createRevalidateHandler` supplies one. |
| `verifyWebhook(headers, body, { secret, toleranceSeconds })` | Checks `webhook-id`, `webhook-timestamp` (within `toleranceSeconds`, default 300), and a `v1,` signature in `webhook-signature` over the raw body. Throws `WebhookVerificationError`. |
| `parseRevalidation(body)` | Reads a verified body as an `aronia.revalidate` message whose `data.tags` are the cache tags to purge. |
| `signWebhook(secret, id, timestamp, body)` | Signs a message for tests. |

`purge` receives the tags and the payload so you can purge an in-process cache, a CDN's purge-by-tag API, or both. `secret` is the webhook's `whsec_...` value.

If you wire `createTagCache` and `handleRevalidate` manually, call `forgetReads()` from `@aronia-cms/client` inside `purge` before `cache.purge(tags)`. Otherwise, a render starting after the purge can join an in-flight read started before it and cache stale content. The framework adapters do this automatically. On runtimes without `WeakRef` or `FinalizationRegistry`, call `client.forgetReads()` directly. Astro does this automatically, and on TanStack Start call it in `aroniaHandler`'s `purge` option.

### Page cache

`createTagCache(options)` is an in-memory page cache keyed by URL and indexed by cache tag, for a front end with no CDN in front of it. The adapters create one when a revalidation secret is configured. See [Caching](/docs/topics/caching) for how the page cache relates to the host cache and a CDN, and [Cache headers and tags](/docs/ref/cache-headers) for headers and tags.

```ts
const cache = createTagCache();
const response = await cache.handle(request, (request) => render(request));
cache.purge(["e:0195f3a2-..."]); // `s:{site}` drops the whole site; `x:{site}` drops collapsed pages
```

`handle(request, render, { deadline })` also accepts a page view's deadline in epoch milliseconds (`0` or `null` means no limit). A request waiting on another request's render stops waiting at the deadline, renders the page itself, and fails immediately if its own limit has elapsed. A failed or uncacheable render is never shared with waiting requests or stored, and the next request tries again.

`budgetTags(tags, sites, max = 200)` applies the tag budget to a tag list. Lists up to `max` stay unchanged. Longer lists collapse to `s:{site}` and `x:{site}` for each site named by `r:`, `l:`, `s:`, and `x:` tags or given in `sites`. If no site is known, it keeps the first `max` tags rather than collapsing a non-empty list to nothing. A `max` below 1 is treated as 1.

If a page's tag or site is purged while the page is rendering, the response is still sent to the visitor, but the cache does not store it.

The cache keeps `GET` responses that are `200`, tagged, public, set no cookie, and do not include `Vary: *`. `HEAD` requests are served from a cached `GET`. Responses include `X-Aronia-Cache: hit` or `miss`. The cache derives a page's site from its `r:`, `l:`, `s:`, and `x:` tags.

#### Cache lifetime and tag budgeting

A page is kept for `ttlMs`. A page with a [cache limit](/docs/how-to/cdn#shorten-one-page-s-lifetime) is kept for the shortest of `ttlMs`, the limit, and the shared lifetime stated in `Cache-Control`, and a hit includes an `Age` header. The cache-limit helpers are `createPageCacheLimit` (tracks the shortest limit on a page), `checkCacheLimit`, `applyCacheLimit`, and `cacheLifetimeSeconds`. `LIMITED_HEADER` is the header adapters mark a limited page with, `PAGE_CACHE_LIMIT_HEADER` carries the limit, and `MAX_CACHE_LIMIT_SECONDS` caps it. `PageCacheLimit` and `PageCacheLimitOptions` type the limit and its options.

The cache indexes every tag a page read, while the response header it stores and sends is capped at `maxTags` (default 200) to `s:{site}` and `x:{site}`. A publish of one entry still purges a large page precisely by its underlying `e:` tags, and `x:{site}` purges a page whose header was collapsed. `s:{site}` purges every page of the site, or every page when no site is known.

| Option | Default | What it does |
| --- | --- | --- |
| `ttlMs` | One hour | How long a page is kept without a purge. |
| `maxEntries` | `1000` | Maximum pages kept. Oldest entries are evicted first. |
| `maxBytes` | 64 MiB | Maximum bytes of stored bodies. Oldest entries are evicted first. A single body over a quarter of this (16 MiB by default) is not kept. |
| `maxVariantsPerPath` | `8` | Maximum variants kept per path, across query strings and `Vary` headers. A further variant replaces an expired one, or the least recently used one with a query string. Variants without a query string are kept. |
| `key` | `defaultCacheKey` | Computes the cache key of a URL from its path and sorted query string, stripping tracking parameters (`utm_*`, `gclid`, `fbclid`, `msclkid`, `mc_cid`, `mc_eid`). |
| `tagHeader` | `Cache-Tag` | Response header carrying the page's cache tags, used to read, cap, and write it. Adapters pass their `tagHeader` to the default cache. |
| `maxTags` | `200` | Maximum tags the stored and sent header carries before collapsing to `s:{site}` and `x:{site}`. |
| `site` | none | Site used for the tag budget when the page's tags name none, as a string or a function of the request. Astro passes a function of the request. TanStack Start passes its `site` option and receives the resolved request site through `Aronia-Site`. |
| `bypass` | none | Requests that never use the cache. |

### Statistics

These helpers send counts to the optional [statistics module](/docs/topics/statistics). Framework adapters call them automatically. Use them directly only for custom search boxes or frameworks without an adapter.

`@aronia-cms/client/statistics` runs in the browser, posts to `/__aronia/collect` on the site's origin, and never throws:

- `countView({ entry, locale })` records a page view once the tab is visible.
- `countMissing()` records the current URL as a 404.
- `countSearches({ settleMs })` returns a `SearchCounter` for a search box. Call `results({ term, locale, results, settled })` whenever results update, and `clicked(entry)` when a visitor opens a result. A search is recorded after `settleMs` (default `2000`) with no new term, immediately when `settled: true`, on a click, or when leaving the page.

`@aronia-cms/client/statistics-element` defines the `<aronia-statistics>` and `<aronia-search>` custom elements for server-rendered pages.

`@aronia-cms/client/collector` runs on the server. `createCollector({ url, token, fetch })` takes functions returning the CMS URL and token, and returns a `StatisticsCollector` exposing three methods:

- `handle(request, context)` handles `/__aronia/collect` and returns `null` for other paths.
- `page(request, response, context)` records a bot fetch.
- `flush(): Promise<void>` sends buffered events immediately.

`looksAutomated(userAgent)` reports whether a user agent says it is automated.

`context` provides `publicUrl`, `site`, and `preview`. Events flush in batches of up to 100 every 10 seconds and are dropped if the CMS rejects them.

### The Authoring client

`@aronia-cms/client/authoring` calls the [Authoring API](/docs/topics/apis) with one typed call per catalog operation, using input and result types generated from the OpenAPI document.

```ts
import { createAuthoringClient } from "@aronia-cms/client/authoring";

const authoring = createAuthoringClient({
  baseUrl: "https://cms.example.com",
  token: () => process.env.ARONIA_TOKEN ?? null,
});

const changeset = await authoring.call("changesets.create", { title: "Spring campaign" });
await authoring.call("entries.update", { entry: pageId, changeset: changeset.id, set: { heading: "Spring is here" } });
```

| Option | Default | What it does |
| --- | --- | --- |
| `baseUrl` | `""` (the same origin) | The host's origin. |
| `token` | (required) | Function returning the bearer token for each call, or `null` for none. May return a `Promise`. |
| `onUnauthorized` | none | Called once on a `401` response. Refresh the token and return `true` to repeat the call. |
| `fetch` | The global `fetch` | A `fetch` implementation. |
| `headers` | `{}` | Extra request headers. |

`call(operation, input, options)` takes these call options:

| Option | What it does |
| --- | --- |
| `dryRun` | Runs the operation in a transaction that is rolled back. |
| `onConfirmToken` | Receives the `Aronia-Confirm-Token` returned by a dry run. |
| `confirmToken` | Sends a confirm token from a dry run of the same call. |
| `idempotencyKey` | Sends `Idempotency-Key`. |
| `signal` | Aborts the call. |

A failed call throws an `AroniaError` with the problem. A file download (`uploads.file`) returns a `Blob`.

`stream(operation, input, options)` opens an operation that returns a live server-sent event stream (`live.stream`) and resolves to the open `Response` so you can read events as they arrive. Pass `undefined` for `input` when the operation takes none. `options` takes `signal` and `lastEventId`, which is sent as `Last-Event-ID` to resume after the last event read. A failed stream throws `AroniaError` with the problem.

`AuthoringInput<"entries.create">` and `AuthoringResult<"entries.create">` name an operation's types, and `buildAuthoringRequest` builds a call's request without sending it. The generated catalog also exports `AUTHORING_API_PATH`, `AUTHORING_ROUTES`, `AuthoringOperations`, `AuthoringOperationName`, `AuthoringRoute` (for `AUTHORING_ROUTES` entries, each with `file` and `stream` booleans), and `Run`. It also exports one `*Input` and `*Result` type per operation, plus the client types `AuthoringClient`, `AuthoringClientOptions`, `AuthoringCallOptions`, `AuthoringStreamOptions`, and `AuthoringRequest`.

## `@aronia-cms/richtext`

```sh
npm install @aronia-cms/richtext
```

Provides rich-text document types (`RichText<C>`, its nodes and marks), pure renderers, and Markdown conversion in both directions. A rich-text field's value is a ProseMirror-shaped document. See the `richText` kind in [Field types and attributes](/docs/ref/field-types).

| Function | What it does |
| --- | --- |
| `toHtml(doc, { components, links })` | Renders a document to an HTML string without a DOM. Escapes text and renders unsafe link schemes as text. `components` renders embedded component types (missing renderers render nothing). Internal links use resolved `url` (falling back to `ref.sys.url`), and `newTab: true` adds `target="_blank" rel="noopener"`. |
| `toPlainText(doc, { component })` | Extracts plain text without markup, separating blocks with a blank line, list items and table rows with a line break, and table cells with a tab. Used for meta descriptions, search, and agents. |
| `fromMarkdown(markdown, { maxNodes, keys })` | Parses Markdown into `{ doc, unsupported, issues }`. |
| `toMarkdown(doc, { component, internalLinks, keyOf, warnings })` | Writes a document as Markdown that `fromMarkdown` reads back as the same document. `warnings` receives `newTab` when a link's setting was dropped. |
| `linkHref(mark, links?)`, `isSafeHref(href)` | Returns a link mark's URL (an internal link's resolved `url`, falling back to `ref.sys.url`), and checks whether a URL uses `https`, `http`, `mailto`, `tel`, or a relative path. |
| `escapeText`, `escapeAttr` | HTML escaping helpers. |
| `emptyRichText()`, `isEmptyRichText(doc)` | Creates an empty document, and tests whether one is empty. |

Additional exports from `@aronia-cms/richtext`:

- Helpers, errors, and constants: `wholeNumber`, `headingLevel`, `isMarkdownSpace`, `keyOfLink`, `isLinkableKey`, `MarkdownTooLargeError` (thrown when `fromMarkdown` exceeds `maxNodes`), `INTERNAL_LINK_SCHEME` (`aronia:`), `KEY_LINK_PREFIX` (`aronia:$`), and the Markdown limits `MARKDOWN_MAX_LENGTH` (200,000), `MARKDOWN_MAX_NESTING` (6), `MARKDOWN_MAX_OUTPUT` (4,000,000), `MARKDOWN_MAX_NODES` (50,000), and `MARKDOWN_MAX_ISSUES` (100).
- Option and result types: `ToHtmlOptions`, `ToPlainTextOptions`, `FromMarkdownOptions`, `ToMarkdownOptions`, `MarkdownResult`, `MarkdownIssue`, `MarkdownDocument`, `MarkdownComponentNode`, `ComponentHtmlRenderer`, and `LinkOrigins`.
- Document types re-exported from `types.js`: `RICH_TEXT_SCHEMA_VERSION`, marks (`BoldMark`, `ItalicMark`, `UnderlineMark`, `StrikeMark`, `CodeMark`, `SubscriptMark`, `SuperscriptMark`, `ExternalLinkAttrs`, `InternalLinkAttrs`, `LinkMark`, `Mark`, `MarkType`), and nodes (`TextNode`, `HardBreakNode`, `InlineNode`, `ParagraphNode`, `HeadingLevel`, `HeadingNode`, `BulletListNode`, `OrderedListNode`, `ListItemNode`, `BlockquoteNode`, `CodeBlockNode`, `HorizontalRuleNode`, `TableCellAttrs`, `TableHeaderNode`, `TableCellNode`, `TableRowNode`, `TableNode`, `BlockNode`, `ComponentLike`, `ComponentNode`, `RichTextNode`, `BlockType`, `BlockNodeOf`, `RichText`, `emptyRichText`, and `isEmptyRichText`).

On a site with a host per locale, pass `links` (`{ locale, origins }`, using the page's locale and `cms.site().origins`) to resolve cross-locale internal links to the target locale's origin. Both `toHtml` and `linkHref` prefer the server's resolved `url` (including query and anchor) and fall back to `ref.sys.url` for documents from older hosts. `url` is ignored on input. A link's `newTab` writes `target="_blank" rel="noopener"` in `toHtml`, React, Astro, and Razor.

Opening a new tab without warning can disorient screen-reader and keyboard users. React's `RichText` can override the link mark to add a visible indicator and screen-reader text, receiving the link's `newTab`. Razor's `<RichTextView>` has the same hook through `<Mark>`. `toHtml` and Astro's `RichText.astro` render fixed markup, so style `a[target="_blank"]` or add the note with CSS there.

```tsx
import { linkHref, type LinkOrigins } from "@aronia-cms/richtext";

const links: LinkOrigins = { locale: page.entry.locale, origins: site.origins };

<RichText
  value={entry.fields.body}
  links={links}
  marks={{
    link: ({ mark, children }) => {
      const href = linkHref(mark, links);
      if (href === null) return <>{children}</>;
      return (
        <a href={href} title={mark.attrs.title} target={mark.attrs.newTab ? "_blank" : undefined} rel={mark.attrs.newTab ? "noopener" : undefined}>
          {children}
          {mark.attrs.newTab ? <span className="visually-hidden"> (opens in a new tab)</span> : null}
        </a>
      );
    },
  }}
/>
```

### Markdown

`fromMarkdown` reads the same subset of GitHub Flavored Markdown as the host's `{ "$markdown": "..." }` input: ATX headings, paragraphs, hard breaks, nested bullet and ordered lists, block quotes, fenced code with a language, thematic breaks, pipe tables, bold, italic, strike, inline code, links with titles, and autolinks.

`[text](aronia:<id>?<query>#<anchor>)` is an internal link with an optional query and anchor. `[text](aronia:$key)` and `[text](aronia:$key#anchor)` link by plan key when `keys` maps that key to an entry ID. Because plan keys may contain `?`, key links support only anchors, and links with a query must use `aronia:<id>`. An anchor or query cannot contain `#`, whitespace, control characters, `(`, `)`, `<`, or `>`. A link breaking that rule stays text and is reported as `unsafeLink`, or `keyLink` for a key link.

What rich text cannot express is kept as text and reported in `unsupported` by kind (`directive`, `html`, `image`, `keyLink`, `nesting`, `tableAlignment`, `unsafeLink`), and in `issues` with its line and column. A document over `maxNodes` (default `MARKDOWN_MAX_NODES`, 50,000) throws `MarkdownTooLargeError`.

A component is a directive at the top level of the document:

```md
:::callout{#tip1 tone=tip title="Read this first"}
The body is **Markdown** too.
:::
```

- Three or more colons and the component type open it. A line of at least as many colons closes it.
- `#tip1` is the component's key, and `name=value` sets a field. Quote a value with `"` or `'` (a backslash escapes the quote), or leave it bare so `true`, `false`, and numbers parse as those types and everything else parses as a string.
- The lines up to the closing colons are parsed as Markdown into `attrs.body`. A write puts it into the component type's first rich-text field.
- A directive inside another block, or one that is not well formed, stays text and is reported as `directive`.

`toMarkdown` writes a component as a directive when Markdown can represent its key, one-line string, number, or boolean fields, and body. Shared components, lists, and objects are omitted unless `component` renders them.

Internal links are written as URLs (using the resolved `url`, or `ref.sys.url` on older hosts). Pass `internalLinks: "ref"` to write `aronia:<id>?<query>#<anchor>` instead, or `aronia:$key` (with optional `#anchor`) when `keyOf` returns a key. Links with a query stay in the ID form. Underline, subscript, superscript, heading IDs, table cell spans, and a link's `newTab` are omitted. Pass `warnings` to receive `newTab` when it was dropped.

## `@aronia-cms/preview`

```sh
npm install @aronia-cms/preview
```

Provides preview support for a server-rendered framework without an adapter. Most sites use it through `@aronia-cms/astro` or `@aronia-cms/tanstack-start`, which wire it up automatically.

### Stega

In the admin preview, the host marks the text of a preview read with its fields' addresses in invisible characters (stega marks), so clicking text opens its field. Marked strings render as they are, but any value used as a key, compared, cut to a length, or put in a URL must be cleaned first.

| Function | What it does |
| --- | --- |
| `stegaClean(value)` | Removes every mark from a string, or deeply from arrays and plain objects. |
| `stegaSplit(value)` | Splits a marked string into `{ text, address, start, end }` pieces, each with the text up to a mark and its address. |
| `stegaDecode(value)` | Returns the address of the first mark, or `null`. |
| `stegaEncode(value, address)`, `stegaEncodeBefore(value, address)` | Adds a mark after or before a value. |
| `hasStega(value)` | Reports whether a string may hold a mark. |
| `previewWantsStega(session, enabled)` | Reports whether a preview read should request marks. True only with a confirmed admin origin unless `enabled` is `false`. |
| `withMarksInTextOnly(html, { keep })` | Returns a rendered page with marks left only in its text and in `alt`, `title`, and `aria-label`. Elements named in `keep` are left as rendered. |

The client strips marks from the path it resolves, and `jsonLd` and the adapters' head helpers clean what they write.

### Editable attributes

Structural elements (an image, a list) contain no text to mark. `editableAttributes(entry, field, active)` returns `{ "data-aronia": "{id}:{locale}:{field}" }` when `active`, and `{}` otherwise. `editableComponentAttributes(entry, field, component, path, active)` addresses a component's field by component key in a list (`sections[k:7Hq2].headline`), without a key in a single-component field (`factBox.title`), or on its own entry when the component is shared.

`componentEdit(of, field, key, sys, active)` returns the `edit` a component's view receives. `of` is the entry or the `edit` of the enclosing component, `key` is `null` for a field's only component, and `sys` is the component's metadata. `edit("headline")` returns the attributes, and `edit.scope` and `edit.active` report where the fields are addressed and whether the page is in preview.

`viewFor(components, type)` picks a view from a map. It returns `null` for a type without one, warning once per type unless the map sets `null`. The adapters' component lists are built on `componentEdit` and `viewFor`.

The React and Astro adapters bind these helpers to the request's preview session.

### Field hints

A preview read that sends `Aronia-Hints: 1` (via `withHints(true)`) receives `sys.hints` on its entry documents. Each key is `{entryId}:{path}` (a shared component uses its own entry and a path from its root). Each value is `{ label, placeholder, kind }`, with `kind` set to `text`, `richText`, `asset`, or `components`. Hints exist only for empty fields that declare a placeholder in `[Display]` or a labels file. Fields marked `[Hidden]`, `[ReadOnly]`, or `[Retired]`, and fields withheld from the reader, receive none. Published reads, read and visitor tokens, and GraphQL ignore the header.

`hintFor(of, path)` returns `{ scope, hint }` for an entry or an `edit` (which carries the page's hints in `edit.hints`), or `null` when the read has no hint for that field. `FieldHintProps` types the `of` and `field` props taken by the adapters' `FieldHint`. The preview package exports `FieldHint`, `FieldHintKind`, and `FieldHintMap`.

The overlay styles `.aronia-hint` spans and hides them in a comparison frame (`compare=1`) or a static picture (`static=1`). See [Placeholders in empty fields](/docs/how-to/field-placeholders#show-placeholders-on-the-previewed-page).

### Preview routes

`handlePreviewRequest(request, { baseUrl, basePath, secureCookie, timeoutMs, fetch })` handles preview's routes and returns `null` for any other path, so it can run first:

| Route | What it does |
| --- | --- |
| `GET {basePath}?path=...` | The bootstrap page. Its script posts the token from the URL fragment, which servers never see. |
| `POST {basePath}` | Checks the token with the host, sets an HttpOnly cookie that expires with it, and redirects to the path. |
| `GET {basePath}/exit` | Clears the cookie and redirects. |
| `GET {basePath}/stream` | Proxies the host's preview event stream with the cookie's token. |

`basePath` defaults to `PREVIEW_PATH` (`/__aronia/preview`). `secureCookie` (default `true`) marks the cookie `Secure`, `SameSite=None`, and `Partitioned`. Browsers treat `http://localhost` as secure. `timeoutMs` (default `10000`) is how long entering a preview and starting its stream wait for the CMS before answering `503`. Every response is `private, no-store`.

`previewTokenOfRequest(request)` returns the request's preview token without validating it. `previewSessionOfRequest(request, { baseUrl })` checks the token against the host and returns `{ token, session }` or `null`. The session includes `site`, `changesets`, `shared`, `expiresAt`, and `adminOrigin` (when the page runs in the admin's pane). A compare token also sets `published` (when reading published content) or `versions` (`{ changeset, side }`, for a published changeset's version overlay). Both are optional, and adapters handle them automatically. `cursor` is an opaque stream position at the time of the check (for `startPreviewBridge`), omitted on older hosts.

### Which site a request is for

`siteOfRequest(cms, request, { site, preview })` returns `{ site, perRequest }`, selecting the site by the same rule `Aronia.Razor` uses:

1. `site` (the adapter's option), else the client's own (`cms.siteId`).
2. The host's only served site.
3. In preview, the preview token's site.
4. The site one of whose origins (any locale's) matches the request's host.
5. The site the host is an alias of, according to `resolve?url=` for the host's root (cached one minute per host).
6. On a probe host (`localhost` or an IP address), or when the first site is not indexable, the first site.

If no site matches, it throws `not_found` with reason `host`, which surfaces proxies that rewrite `Host`. `perRequest` is `true` when the site came from steps 3 to 6, so responses vary on `Host`. Served sites come from `cms.sites()`, which the client caches for one minute.

### Bridge and overlay

These run in the browser:

- `startPreviewBridge({ cursor, refresh, streamUrl, onExpired, debounceMs })` listens to the preview stream and calls `refresh` when a draft in the stack changes (collapsing changes within `debounceMs`, default `150`). Pass the session's `cursor` so changes saved between page render and stream open trigger a single refresh. When the token expires, it reloads unless `onExpired` overrides it. If the stream disconnects (such as during a host restart), the bridge reconnects with backoff (2 seconds up to 30 seconds) and refreshes once if any changes were missed. Returns a cleanup function.
- `mountPreviewOverlay({ session, exitUrl, adminOrigin })` adds the preview badge with its Exit link and the visual-editing overlay that talks to the admin. Returns a cleanup function.

### Slots

Two admin tabs can preview different stacks of the same site. Each admin tab has a slot, and every request from its frame identifies that slot. Fetches send the `aronia-preview-slot` header, full-page loads send the `aronia_slot` query parameter, and the stream uses `?slot=`. A browser keeps cookies for at most sixteen slots (`MAX_PREVIEW_SLOTS`). The bridge and overlay configure slot transport automatically. For your own code:

- `installSlotTransport(document?)` makes the frame's same-origin fetches, links, and forms name its slot.
- `reloadPreview(document?)` reloads the page with the slot in its URL.
- `claimPreviewSlot(document?)` returns the frame's slot, or `null` outside the admin.
- `withSlotParam(url, slot)` and `withoutSlotParam(path)` add and remove the parameter.

Lower-level exports for wiring preview yourself:

- Server helpers: `addressLocale`, `bootstrapPage`, `bootstrapScript`, `checkPreviewToken`, `clearPreviewCookie`, `enterPreview`, `exitPreview`, `handlePreviewRequest`, `isPreviewToken`, `isProbeHost`, `isSameOriginPost`, `localeOfRequest`, `normalizeOrigin`, `previewCookie`, `previewSessionOf`, `previewSessionOfRequest`, `previewStream`, `previewTokenFrom`, `previewTokenOfRequest`, `readsPreviewSelector`, `redirectOfRequest`, `requestedPreviewLocale`, `requestedPreviewSlot`, `resolveOfRequest`, `safeRedirectPath`, `siteOfRequest`, and `PREVIEW_PATH`.
- Slot helpers: `isPreviewLocale`, `isPreviewSlot`, `previewSlotFrom`, `readSlotState`, `slotAdminCookieName`, `slotCookieName`, and `MAX_PREVIEW_SLOTS`.
- Editable-scope helpers: `componentScope`, `editableRef`, `entryScope`, and `parseEditableRef`. These are the scope and ref helpers `editableAttributes` and `componentEdit` are built from.
- Bridge and overlay helpers and constants: `describeStack`, `holdRefreshes`, `pathWithin`, `readHighlight`, `readOpened`, `readPatch`, `readPoint`, `anchorsAt`, `fingerprint`, `lineTarget`, `readOutline`, `readScrollTo`, `PREVIEW_ADMIN_COOKIE`, `PREVIEW_COOKIE`, `PREVIEW_LOCALE_HEADER`, `PREVIEW_LOCALE_PARAM`, `PREVIEW_SLOT_COOKIE`, `PREVIEW_SLOT_HEADER`, `PREVIEW_SLOT_PARAM`, `PREVIEW_SLOT_STORAGE`, `PREVIEW_SLOT_WINDOW_NAME`, `PREVIEW_FEATURES`, `PREVIEW_PROTOCOL_VERSION`, and `STATIC_FEATURES`.
- Types: `PreviewSession`, `PreviewVersions`, `PreviewOptions`, `RequestResolvers`, `RequestSite`, `RequestSiteChoice`, `SiteSource`, `BridgeOptions`, `OverlayOptions`, `SlotState`, `StegaSegment`, `MarkupOptions`, `ComponentField`, `ComponentIn`, `EditableAttributes`, `EditableComponent`, `EditableEntry`, `EditableScope`, `FieldHint`, `FieldHintKind`, `FieldHintMap`, `FieldPath`, `ComponentViewProps`, `Edit`, `EditPath`, `FieldHintProps`, `FieldHolding`, `HintPath`, `OutlineEntry`, `OutlineMessage`, `OutlineStyle`, `PlacedRegion`, `ScrollAnchor`, `ScrollMessage`, `ScrollToMessage`, and bridge messages (`EditMessage`, `EditMessages`, `EditableField`, `FieldsMessage`, `FocusMessage`, `HighlightMessage`, `OpenMode`, `OpenedMessage`, `PatchMessage`, `PointMessage`, `ReadyMessage`, `RegionMessage`, `RegionRect`).

## `@aronia-cms/react`

```sh
npm install @aronia-cms/react @aronia-cms/client
```

| Export | What it is |
| --- | --- |
| `ComponentList` | Renders a field's components (`items`) using `components`, with `of` (entry or parent `edit`) and `field`. Each view receives `ComponentViewProps<C>` (`fields`, `componentKey`, `edit`) plus optional `props`. Missing views are type errors, and `null` omits a type. `children(view, item)` wraps each rendered view. |
| `ComponentItem` | The same for a field holding one component (`value`), including `props`. Renders nothing when `null`. |
| `RichText` | Renders a rich-text field (`value`) as React elements with the same output as `toHtml`. `components` maps allowed embedded component types (required when the field allows components). `marks` and `nodes` override marks and blocks. `className`, `links`, `of`, and `field` configure the wrapper, links, and editing. |
| `Image` | Renders an asset stub (`asset`) as a `<picture>` from `pictureOf`, accepting `sizes`, `preset`, `widths`, `formats`, `alt`, `priority`, `pictureClassName`, and any `<img>` attribute. `className` goes on `<img>`, and `pictureClassName` goes on `<picture>`. SVGs and other untransformable files render as a plain `<img>` without `<picture>`. |
| `FieldHint` | `<FieldHint of={entry} field="heading" />` renders an empty field's placeholder hint in preview. In a component view, pass `of={edit}` and the component's field path. Renders nothing outside preview or when the field has no hint, leaving published HTML unchanged. See [Placeholders in empty fields](/docs/how-to/field-placeholders#show-placeholders-on-the-previewed-page). |
| `defineTemplates<Schema>()({ ... })` | Declares the registry, one component per page type (a missing one is a type error unless the registry has a `fallback`). A template can define `head(entry)` returning `{ title?, description?, noIndex?, canonical?, image?, type?, shareTitle? }`, `jsonLd(entry, context)` for what the page is about, and `componentJsonLd(entry, context)` for its component views' nodes. |
| `defineComponentView(view, jsonLd)` | Attaches `jsonLd(fields, context, component)` to a React component view, so `ComponentViews<C, P>` accepts it. A view can also set `View.jsonLd` directly. |
| `componentJsonLd(items, components, context)` | The nodes the `jsonLd` of a component's or a list's views add to the page's structured data, in render order. Takes one component, a list, or `null`; views without `jsonLd` and `null` results add nothing. Call it from a template's `componentJsonLd`, including for nested views after their parent's own node. |
| `defineRichTextComponentView(view, jsonLd)` | Attaches `jsonLd(fields, context, component)` to a rich-text component view, so `RichTextComponents<C>` accepts it. |
| `richTextComponentJsonLd(value, components, context)` | The nodes the embedded component views in a rich-text value add, in document order. The third argument gets the node's key, type, `sys` and fields. |
| `PageTemplate` | Renders the template for `page.entry.type` from `templates` and provides `page` to `usePage` and nested component views. |
| `PageProvider` | Provides `page` to `usePage` when rendering templates manually (`{ page, children }`). `PageTemplate` wraps its template in `PageProvider` automatically. |
| `usePage<Schema>()` | Returns the current resolved page (`entry`, `route`, `breadcrumbs`), or `null` outside `PageTemplate` or `PageProvider`. Like `usePreview`, it is a hook, so pass needed values as props to islands that hydrate in the browser. In preview, `id`, `type`, and `locale` are safe to compare, while text fields need `stegaClean`. |
| `pageHead(templates, page)` | Returns the page's title, description, `noIndex`, `canonical`, `image`, `type`, `shareTitle`, `jsonLd`, and `componentJsonLd` from its template without stega marks. `noIndex` is additive, so preview pages and non-indexable sites stay `noindex`. |
| `PreviewProvider`, `usePreview()` | Provides and reads the preview session (`null` outside preview). |
| `useEditable()` | Returns `editable(entry, "heading")` and `editable.component(entry, "sections", section, "headline")`, which output `data-aronia` in preview and nothing outside it. |
| `PreviewBridge` | Mounts the badge, overlay, and bridge, calling `refresh` when a draft changes. Renders nothing and does nothing outside preview. |
| `stegaClean`, `stegaSplit`, `stegaDecode`, `stegaEncode` | Re-exported from `@aronia-cms/preview`. |

In `ComponentList`, `props` is an object or a function of the item, spread after `fields`, `componentKey`, and `edit`. A view mapped to `null` is omitted and not passed to `children`. In `RichText`, each component renderer receives `fields`, `componentKey`, `edit`, and `node`. A `marks.link` override receives `newTab`, `className` wraps the output in a `<div>`, and `links`, `of`, and `field` work as in `toHtml` and `ComponentList`.

`ComponentViews<C, P>` types a view map whose views accept extra props `P` (any object type, including a named interface). `ComponentList` and `ComponentItem` infer `P` from `props`, not from `components`, and require `props` when a view needs it. The keys `fields`, `componentKey`, `edit`, and React's `key` are reserved and rejected in `props` at the type level, in both an object and a function's result. `ComponentViewExtras` names the extra-props constraint, and `ComponentViewPropsOption<C, P>` names the object-or-function argument.

Also exported are the prop types `ComponentItemProps`, `ComponentListProps`, `ImageProps`, `RichTextProps`, `RichTextComponentProps`, `RichTextMarks`, `RichTextNodes`, `PageHead`, `Template`, `Templates`, `TemplateProps`, `TemplateHead`, `Edit`, `StegaSegment`, `Editable`, `ComponentView`, `ComponentJsonLd`, `ComponentJsonLdRegistry`, `ComponentViewProps`, `FieldHintProps`, `RichTextComponent`, `RichTextComponentJsonLd`, and `RichTextComponents`.

#### Component structured data

React, Astro and TanStack Start compute the head before rendering the body, so a template's `componentJsonLd(entry, context)` collects its views' nodes itself with `componentJsonLd(fields, views, context)` for component fields or `richTextComponentJsonLd(value, views, context)` for rich text, in render order. Each view's static `jsonLd(fields, context, component)` returns one node or a list; a view without it, or returning `null`, adds nothing. A view with nested components calls `componentJsonLd` for them after its own node. Razor collects component views' nodes automatically.

`image` in a template's `head` is `{ url, alt?, width?, height? } | null`, typically from `shareImageOf(asset, preset?)`. `type` defaults to `website`; `shareTitle` overrides `og:title`. `pageHead` cleans the head's text of stega marks and returns `title`, `description`, `noIndex`, `canonical`, `image`, `type`, `shareTitle`, `jsonLd`, and `componentJsonLd`.

`seoHead` in the Astro and TanStack Start adapters writes `og:title`, `og:description`, `og:type`, `og:url`, `og:site_name`, and, with an origin, `og:image`, `og:image:alt`, `og:image:width`, `og:image:height`, and `twitter:card: summary_large_image`. A `defaultImage` is used when the page has no image; all text is cleaned of stega marks. Without an origin it omits image tags. A template's `noIndex: false` cannot turn off `noindex` for a preview page or a non-indexable site.

## `@aronia-cms/testing`

```sh
npm install -D @aronia-cms/testing @playwright/test
```

Playwright fixtures give each worker its own changeset and preview token on a running host. The fixtures reach the host at `ARONIA_URL` (default `http://localhost:5180`) with the Authoring API token in `ARONIA_TOKEN`.

- `@aronia-cms/testing` exports `definePlan` and `deterministicId`. Type a seed plan with `as const satisfies Plan<Schema>` using the generated `Schema`, with each key's entry ID in `refs`. It also exports the framework-free session helpers `Cms`, `AroniaSession`, `Sandbox`, `WorkerSpace`, and `PREVIEW_COOKIE`, and the types `DefinedPlan`, `Plan`, `PlanKeys`, `PlanStep`, `PlanTarget`, `PlanValue`, `AroniaTestingOptions`, `CreateOptions`, `Created`, `LeftoverOptions`, `Leftovers`, and `SandboxOptions`.
- `@aronia-cms/testing/playwright` exports `aroniaTest`, `aroniaGlobalSetup`, and `expect`, and the fixture types `AroniaFixtureOptions`, `AroniaTestFixtures`, and `AroniaWorkerFixtures`.

See [Test your site](/docs/how-to/testing) for a walkthrough, or [Test a front end with Playwright](/docs/how-to/test-a-front-end) for the Playwright fixtures.

## `aronia-cms`

```sh
npx aronia-cms codegen
```

`aronia-cms` runs the native `aronia` [CLI](/docs/ref/cli) binary in a JavaScript project with no .NET SDK, with the same arguments, standard streams, and exit code. Each platform's binary is an optional dependency (`@aronia-cms/cli-linux-x64`, `@aronia-cms/cli-linux-arm64`, `@aronia-cms/cli-darwin-arm64`, `@aronia-cms/cli-win32-x64`), so the package manager installs only the one that fits. Installing with `--omit=optional` omits it.

Importing `aronia-cms` as a module exports the launcher's platform lookup: `PLATFORMS`, `PlatformKey`, `platformPackage`, `resolveBinary`, `binaryEnvironment`, `ResolveOptions`, and `Resolved`.

| Variable | Effect |
| --- | --- |
| `ARONIA_CLI_PATH` | An `aronia` binary to run instead of the installed one. |
| `ARONIA_COMMAND` | How the CLI writes its own command line in hints and fixes. The launcher sets it to `npx aronia-cms` unless it is already set. |

On another platform, install the CLI with `dotnet tool install -g Aronia.Cli` or from the GitHub release.

Source: https://getaronia.com/docs/ref/js/client
