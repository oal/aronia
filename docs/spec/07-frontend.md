# 07 Frontend

The goal: a front-end developer picks TanStack Start, Astro, Nuxt, SvelteKit or Next.js. They get full SSR, precise
generated types, preview and visual editing, and exact cache invalidation, with very little framework-specific
code in the SDK. A .NET developer can also stay in C#: [the Razor front end](#the-razor-front-end-m19) (M19).

## Layers

```
aronia.schema.json ──aronia codegen──▶ aronia.gen.ts (types, schema map, query metadata)
                                               │
@aronia-cms/client  (fetch-based, framework-free, runs on Node, Bun, Deno, workers, edge)
@aronia-cms/richtext (AST types, toHtml / toPlainText / toMarkdown)
@aronia-cms/preview  (preview session + SSE bridge + visual-editing overlay, framework-free)
                  (and in @aronia-cms/client: image URLs, Standard Webhooks verification, the tag-indexed page cache)
      │
@aronia-cms/react · @aronia-cms/vue · @aronia-cms/svelte · @aronia-cms/astro   (RichText, Image, editable attributes)
      │
@aronia-cms/tanstack-start · @aronia-cms/nuxt · @aronia-cms/sveltekit · (Astro and Next.js via the above)
   (catch-all route helper, preview handshake route, revalidate endpoint, cache-tag headers)
```

**Rule: adapters stay thin.** Framework adapters wire the framework-free packages into one framework's routing,
headers and refresh mechanism, and nothing more. Every behaviour lives in the framework-free packages and is tested
once. Framework packages that accumulate virtual modules, `globalThis` provider hacks and
`Function.toString()` inlining couple themselves to a framework's internals; these stay thin.

## Codegen

`aronia codegen` reads the manifest (a local file, or a running host with `--from`) and writes one module, by default
`src/aronia.gen.ts`. `--watch` regenerates when the manifest changes. It never needs a running server when it has
the manifest.

- The manifest comes from `--manifest <file>`, or from `--from <environment|url>` (an environment in
  [`aronia.json`](11-dx-testing.md#aroniajson) or a host's base URL; the CLI reads `GET /api/query/v1/schema`), or
  else from the model project `aronia.json` names. The output path comes from `--out`, then `codegen.output` in
  `aronia.json`.
- `--check` writes nothing and fails with exit code 5 (`conflict`/`generatedStale`) when the module is out of date,
  for CI.
- The output is deterministic and doesn't record where the manifest came from, so a file and a host serving the
  same manifest give the same text.

```ts
// generated
export type Article = Entry<"article", {
  heading: string;
  summary: string | null;
  body: RichText<Hero | Faq>;          // embedded components the field allows
  hero: AssetStub<"image"> | null;
  publishedOn: IsoDate;
  author: RefStub<"author"> | null;
  related: RefStub<"article">[];
  sections: (Hero | Faq)[];             // discriminated on `type`
  seo: { title: string | null; description: string | null; noIndex: boolean };
  readingMinutes: number;               // [Computed]
}, Locale>;
export type Hero = Component<"hero", { headline: string; callToAction: Link | null; background: AssetStub<"image"> | null }>;
export type Section = Hero | Faq;
export type AnyComponent = Hero | Faq | MenuItem;
export type AnyStandaloneComponent = Hero;
export type AnyEmbeddedComponent = Faq | MenuItem;
export type PageType = Article | LandingPage | HomePage;
export type SiteId = "main" | "docs";
export type Locale = "en" | "nb";
export interface Schema { types: { article: Article; author: Author; /* … */ }; sites: { main: { locales: "en" | "nb" } } }
export const schema = { /* filterable/sortable fields, selection metadata */ } as const;
```

- **Nullable fields are `| null`, and nothing else is.** A field is `T | null` exactly when the manifest says
  `nullable`, and a required field is never nullable. Never `?:`. The exception at run time is a retired field: a required
  reference in one, its own or that of a field inside it, can read as `null` though its type isn't nullable, since nothing keeps
  its target live ([04](04-schema.md#schema-migrations)).
- **Component lists are discriminated unions.** Typing blocks as `{ _block_type: string; [k]: unknown }` is the
  biggest typegen gap to avoid.
- Authoring types (`Draft<Article>`) are partial, because drafts may be incomplete.
- Other targets (Swift, Kotlin, C# for a .NET front end) can be added later from the same manifest.

### What codegen writes today

The M1 slice, for the [field kinds the manifest has today](04-schema.md#what-this-version-supports):

- Per content type, `export type Article = Aronia.Entry<"article", ArticleFields, Locale>` and an `ArticleFields`
  interface with one documented property per field (title field, required, constraints, default). The packages are
  imported as namespaces (`import type * as Aronia from "@aronia-cms/client"`, `* as AroniaRichText from
  "@aronia-cms/richtext"`), so a content type can't be one of the module's own names (`Schema`,
  `PageType`, `EntryType`, `TypeKey`, `AnyComponent`, `AnyStandaloneComponent`, `AnyEmbeddedComponent`, `SiteId`,
  `Locale`, `ResolveResult`, `Aronia`, `AroniaRichText`) or a TypeScript reserved word; no two declared names
  (types, `…Fields`, `…Entry`, plain objects) may clash. Codegen refuses each with `nameCollision`. Property names and
  enum members may be reserved words.
- Kinds map to `string` (`text`, `slug`, and `decimal`, which is precision-safe as a string), `number`, `boolean`,
  `Aronia.IsoDate`, `Aronia.IsoTime`, `Aronia.IsoInstant` (strings with a phantom brand that keeps them apart),
  `Aronia.GeoPoint`, `Aronia.JsonValue` (`json`), an enum's own literal union (`export type PageStatus = "draft" |
  "inReview"`), `T[]` for lists of primitives, and `AroniaRichText.RichText`, or `AroniaRichText.RichText<Faq |
  Hero>` for rich text that embeds components. A kind the CLI doesn't know stops codegen (`unsupportedFieldKind`)
  instead of producing a loose type.
- Computed values are properties of the fields interface too, documented as computed and read-only.
- References are stubs narrowed to the keys they may point to: `Aronia.RefStub<"author">`,
  `Aronia.RefStub<"tag">[]`, `Aronia.AssetStub<"image">`; links are `Aronia.Link` (narrow on `kind`). When `select`
  arrives (M4/M5), a selected reference's type is looked up by key in `Schema["types"]`, so the generated types
  don't change; the runtime `schema` constant already lists each reference field's `targets`.
- Component types are `export type Hero = Aronia.Component<"hero", HeroFields>` (`key`, `type`, `sys.ref`,
  `fields`); component fields are discriminated unions (`(Faq | Hero)[]`). A standalone component type also gets
  `HeroEntry` (`Aronia.Entry<"hero", HeroFields, Locale>`), which is what `Schema.types.hero` and `EntryType` hold. The
  module also writes three unions of all its component types: `AnyComponent` (all of them, the built-in `menuItem`
  included), `AnyStandaloneComponent` and `AnyEmbeddedComponent`; a shared registry is `ComponentViews<AnyComponent>`,
  and `Exclude<AnyComponent, { type: "menuItem" }>` leaves the built-in menu item out. Retired types stay in the
  unions while they are still served. Plain objects are interfaces named after the record (`SeoMeta`). Localization
  doesn't change the published shape; field docs say `Localized.`
- `PageType` and `EntryType` (unions discriminated on `type`), `TypeKey`, `SiteId`, `Locale` (a locale the host serves
  but the generated types don't know yet still arrives at run time), the `Schema` interface that types
  `createClient<Schema>()`, `ResolveResult`, and the runtime `schema` constant (hash, sites, and
  per type its kind, title field and field kinds). `manifestHash` matches the `Aronia-Schema` header. As of M5-A the
  `Schema` interface also carries what the typed query builder needs: `filters` (per type, each `[Filterable]` field
  with its kind, which decides its operators), `sorts` (per type, the `[Sortable]` fields as a union), `singletons`
  (each singleton type, `true` when keyed) and `presets` (the image preset names); the runtime `schema` marks fields
  `filterable`/`sortable`, singleton types `singleton` (with `singletonKey`), and lists `presets` with their sizes
  (`width` and `height`, `null` when the model doesn't set one).
- `Draft<Article>` and `FieldPatch<Article>` come from `@aronia-cms/client` as generic types over the generated ones,
  so they need no generated code. A draft can be incomplete at any depth (`DraftValue<T>`): every field, and every
  field of a plain object or embedded component, may be `null`, and a shared component whose entry isn't published
  comes back with `fields: null`; lists stay lists, and whole values (rich text, stubs, links, geo points) stay as
  they are. `packages/client/test/draft.test.ts` checks it against a real authoring read
  (`tests/fixtures/authoring/article-draft.json`, kept by the .NET integration tests).

## Two ways to query, one engine

Front-end developers choose the style they prefer, per project or per query. Both hit the same query engine, so
filtering, partial loading, reference expansion, visibility, previews and cache tags behave the same way
([ADR 0017](../adr/0017-one-query-engine-rest-and-graphql.md)).

GraphQL ships in v1. The v0 dogfood cut has the typed client only.

| | Typed client (REST) | GraphQL (from v1) |
|---|---|---|
| Write queries as | A typed object (`select`, `where`, `sort`) | GraphQL documents and fragments |
| Types come from | `aronia.gen.ts` plus inference from `select` | `aronia.graphql` with gql.tada or GraphQL Codegen |
| Best for | Simple pages, scripts, agents, quick starts | Complex pages, fragments colocated with components, teams fluent in GraphQL |
| Caching in production | `GET` with a canonical query string | Trusted documents over `GET`, registered at build time |
| Needs a running server for types | No | No (the SDL is generated from the manifest) |

`aronia codegen` writes `aronia.gen.ts`, and from v1 also `aronia.graphql`. With `--graphql-documents <glob>` it also
extracts and registers trusted documents. As built (M9-B1): the model build writes `aronia.graphql` beside
`aronia.schema.json` (front ends can point gql.tada or GraphQL Codegen at it, or at `GET /api/query/v1/graphql/schema`).

**As built (M9-B2): the GraphQL path to the front end.**

- **Codegen.** With `--graphql` (or `codegen.graphql` in `aronia.json`) `aronia codegen` also writes
  `aronia.introspection.gen.ts` beside `aronia.gen.ts`: the schema's introspection (the standard `__schema` result,
  descriptions left out, one type per line) as an `as const` object, with `AroniaScalars` (`Date` and `DateTime` as
  strings, `JSON` as `AroniaJsonValue`). It is computed from the SDL the shared schema writer gives for the manifest (the
  writer the model build and the host use, compiled into the CLI as source, so the CLI stays protocol-only; a test
  checks it equals the host's own introspection type for type), so it works from a manifest file or `--from` a host.
  gql.tada takes it as `initGraphQLTada<{ introspection: typeof introspection; scalars: AroniaScalars }>()`; GraphQL
  Codegen reads the committed `aronia.graphql`.
- **Trusted documents.** With `--graphql-documents <glob>` (repeatable; or `codegen.graphql.documents`, globs relative
  to `aronia.json`) codegen reads the front end's sources: every `graphql(`…`)`, `gql(`…`)` and `` graphql`…` `` in
  TypeScript and JavaScript (outside comments and quoted strings; no `${}` in them: compose with fragments), every
  `graphql("…")`/`graphql('…')` whose argument is one string literal (since M10-A; a concatenation is
  `interpolatedDocument`), and whole
  `.graphql`/`.gql` files; `node_modules`, `dist`, dot folders and generated `*.gen.*` files are skipped. Each named query
  becomes one trusted document: its own text, then each fragment it spreads (directly or through other fragments) in
  name order, a blank line between them; its id is the lowercase hex SHA-256 of that text. Operation names must be
  unique, and a fragment name means one fragment (`duplicateOperation`, `duplicateFragment`, `missingFragment`,
  `anonymousOperation`, `interpolatedDocument`; mutations are refused). It writes `aronia.documents.gen.ts` (`export
  const documents = { ArticleDetails: { id, query } } as const satisfies TrustedDocuments`) and `aronia.documents.json`
  (`{ "<id>": "<text>" }`, the persisted-documents shape GraphQL Codegen and gql.tada write too). `--check` covers all
  of them. `aronia graphql register [manifest]` sends a manifest to the host (`graphql.registerDocuments`, in chunks of
  500; each id must be its text's hash) before the front end is deployed; `aronia graphql ls` lists what is registered,
  each checked against the schema served now.
- **The client's `graphql` call.** `cms.graphql(document, variables?, options?)` takes any typed document that carries
  `__apiType` (gql.tada's `TadaDocumentNode`, GraphQL Codegen's `TypedDocumentNode` or `TypedDocumentString`;
  `DocumentDecoration` in `@aronia-cms/client`), a string, or a document that carries its own id (`documentId`,
  `__meta__.hash`). Variables are typed by the document (required when it declares a required one). It finds the
  operation's id and text in `createClient({ documents })` by operation name; with `trustedDocuments` (default: when
  `NODE_ENV` is `production`, read as the literal `process.env.NODE_ENV` that bundlers replace in browser and edge
  bundles, and `false` where nothing replaced it and there is no `process`) it sends `GET /graphql?id=…&variables=…` (keys sorted, so equal calls share a CDN entry; a
  POST with `documentId` when the URL would pass `batchGetLimit`), otherwise the text: since M10-A the document's own
  text (a string's, a parsed document's `loc.source.body`, or the document printed from its syntax tree, since gql.tada
  keeps no source for operations), so development runs what the code says even before codegen runs again. When the
  document's own text and its entry in `documents` differ (compared token by token, definitions in any order) the
  documents module is **stale**: in development the client warns once per operation and sends its own text; with
  `trustedDocuments` it throws a `TypeError` instead of sending an id that names another document. Either way the fix
  is to **rerun `aronia codegen`** (and `aronia graphql register` where documents are registered). An id the host doesn't know is
  sent again as text, once, as automatic persisted queries do: a development host runs it, a production host refuses
  ad-hoc documents and that refusal is the error. It returns `{ data, errors, cacheTags }`: `data` typed, a root field's
  problem in `errors` (its field null); a request that ran nothing throws a `AroniaError` with the GraphQL error's
  `code`, `reason`, `status` and `hint`. Cache tags (the header and `extensions.cacheTags`) reach the tag collector as a
  REST call's do, and `withToken` sends a preview token, so `@aronia-cms/tanstack-start`'s `withRequest` merges a GraphQL
  call's tags into the page's `Cache-Tag` (and the page cache) and reads the preview stack with no change. A root field
  reads the site its arguments name, so a client bound to a site (`cms.forSite(site)`, or `createClient`'s `site`) fills
  in a `$site` the document's operation declares and the call didn't give (an explicit value, `null` included, stays);
  a document without a `$site` variable is sent as it is. That is how a page's GraphQL follows the adapters' site per
  request.
- **The sample** (`samples/web`) renders the article page's author card and tags through GraphQL: gql.tada over the
  generated introspection (`src/graphql`), the `ArticleDetails` query with its `AuthorCard` fragment, and a server
  function calling `client.graphql` inside `withRequest`; the rest stays on the typed REST client. `scripts/e2e-m1.sh`
  renders it against a production host, where only the registered document runs.

## The client and the typed query builder

```ts
import { aroniaUrl, createClient } from "@aronia-cms/client";
import { schema, type Schema } from "./aronia.gen";

export const cms = createClient<Schema>({
  baseUrl: aroniaUrl("http://localhost:5180"),   // ARONIA_URL; the address here is development's
  site: "main",
  token: process.env.ARONIA_READ_TOKEN,   // optional for public sites; server-only
  schema,
});

const articles = await cms.entries("article", {
  locale: "en",
  where: { publishedOn: { gte: "2027-01-01" } },  // only [Filterable] fields autocomplete
  sort: ["-publishedOn"],
  select: { heading: true, summary: true, hero: { preset: ["card"] }, author: { name: true, portrait: true } },
  limit: 12,
});
// articles.items[0].fields.author is { id, type, sys, fields: { name, portrait } } | null; inferred from `select`
// articles.items[0].fields.hero?.presets.card is a ready URL; preset names are a literal union from the manifest

// A page shell in one round trip, with merged cache tags
const { page, menu, related } = await cms.batch({
  page:    cms.q.resolve(path, { select: { heading: true, body: true, sections: true } }),
  menu:    cms.q.singleton("menu", { key: "primary" }),
  related: cms.q.entries("article", { where: { tags: { contains: tagId } }, limit: 4, select: { heading: true } }),
});
```

- `select` is a typed object, and the result type is inferred from it. On the wire it becomes the compact `select`
  syntax ([06 API](06-api.md#paging-selection-filtering)), with sorted keys so equal queries hit the same CDN
  cache entry. Since v1 a query that may return several types (`resolve`, `resolveUrl`) takes per-type fragments,
  `"...post": { authors: { name: true } }`, merged into the shared selection for entries of that type (REST's
  `...post{authors{name}}`); the result is a union with each type's own fields.
- The client has no runtime dependencies. It supports `AbortSignal`, timeouts, retries (GET only) and in-flight
  de-duplication. It reads `meta.cacheTags` and adds them to a **tag collector** for the current request
  (`cms.withTags(collector)`, set up by the adapters).
- **Time limits.** `timeoutMs` (default 10 000) and `retries` (default 1) are per attempt: a GET is retried after a
  network failure (a refused or dropped connection, not a timeout) or a 502, 503 or 504, waiting 100 ms, 200 ms, and so
  on. **A timeout is not retried.** A read can also have one total deadline: `deadlineMs` on `createClient` (each read
  gets that much from when it starts), `{ deadlineMs }` on a call, or `client.withDeadline(at)` with an absolute time
  (`Date.now() + ms`), which every client made from it keeps (`withTags`, `withToken`, `withVisitor`, `forSite`, …) so
  every read of one page view shares it. A read past its deadline fails at once with a `DeadlineError` (code
  `unavailable`, reason `deadline`, status 0) instead of starting; one already waiting stops waiting at it. A shared
  in-flight GET (and a kept `site()`/`sites()` answer being refreshed) is not aborted by one caller's deadline: that
  caller stops waiting, the others still get the answer. When a caller gives up on a shared read at its deadline, new
  callers no longer join it (they start a fresh read); those already waiting keep it. Giving up on a kept `site()` or
  `sites()` answer never drops the last good answer: if the limit runs out during a refresh and there is a good answer
  within its day (`SITE_STALE_MS`), that answer is returned, and stands for a minute (then the host is asked again);
  a late answer fills the entry unless a newer read has answered, and a `/sites` list always slower than the limit still gives
  `site()` the last good answer. A timeout while reading the body is `unavailable`/`timeout` and is not retried either. `0` means no limit for
  `deadlineMs` on the client, on a call, on `loadPage`/`withRequest`, and for `withDeadline(0)` (`null` removes it too);
  a limit too large for a JavaScript timer is capped at 2^31 - 1 ms (about 24.8 days). `feed()` is not a page view:
  neither the client's `deadlineMs` nor `withDeadline` limits it unless a call names its own `deadlineMs`. A static
  build and the Astro content layer loader use the same client, so they do not retry a timed-out read either: one slow
  answer can fail a build unless `timeoutMs`/`deadlineMs` is raised. **What the total limit does to a page that is slow
  but working:** the page view is cut at the limit with the deadline error (its error page, never a half-written page),
  even if the CMS would have answered a moment later; the next request starts a fresh page view with a fresh limit, and
  the abandoned read goes on without it. In development the limit applies too: a cold start's first compile (JavaScript)
  can use it up, so raise it there when needed.
- `batch()` sends one `GET /batch` with a deterministic encoding, so it is CDN-cacheable, and falls back to `POST`
  for large batches. Each key is typed by its sub-query.
- Errors are thrown as `AroniaError`, carrying the problem's `code`, `reason`, `hint` and `fix`, all typed. A
  network failure or timeout is `code: "unavailable"` with `reason: "unreachable"` or `"timeout"` and status 0. The
  problem's `errors` are the error's `fieldErrors` (empty when it names none): an error object with an array `errors`
  reads as an aggregate to error reporters (Astro's dev overlay reports its first item, and failed on an empty one).

**What exists today (M1):** `createClient`, `resolve`, and logical query descriptors: `cms.q.resolve(path)` returns
`{ kind: "resolve", args: { site, path } }`, `cms.run(query)` sends it, and `buildRequest` is the one place that
turns a descriptor into a URL. A batch entry is the same descriptor as `{ [kind]: args }` (`toBatchEntry`), exactly
the encoding in [06 API](06-api.md#batch), so `batch` and the typed builder compose descriptors and never parse URLs.
Also: timeouts, one retry for GETs on network failures and 502/503/504, in-flight de-duplication,
`withTags(collector)` with `createTagCollector()` (tags from the configurable header, `cacheTagHeader`, default
`Cache-Tag`, plus `meta.cacheTags` in the body; failed responses report theirs too, so a resolve miss's
`r:{site}:{locale}` reaches the page), `withToken(token)` and a per-request `token` (the seam preview tokens use),
and `AroniaError` (with the failed response's `cacheTags`; a 200 whose body isn't JSON is `internal`/`badResponse`).
The default site is the schema's only site. A client on a schema with several sites and no `site` has none (`cms.siteId` is null; `cms.schemaHash` is the generated schema's hash, or null without one): a query that
needs a site and names none throws, pointing at `cms.forSite(site)`, a client bound to one site that keeps the token,
visitor, stega and tag collector (the adapters bind each request's client so; [several sites](#several-sites-in-one-app)).

**As built (M5-A): the typed query builder.** `cms.q` builds descriptors for every kind: `resolve(path)`,
`entries(type)`, `counts(type, field)`, `entry(id, { type })`, `tree()`, `singleton(type, { key })`, `routes()`, `search(q, { type })`,
`feed()` and `batch({ name: query })`; `cms.resolve`, `cms.entries` … send them, and `cms.pages(query)` iterates a
paged listing, search, routes or a tree by `next`. `q.tree()` (sent alone or in a batch) is one page of the tree's walk
(`{ items, next, meta: { treeVersion } }`, each item typed with `depth` and `hasChildren`); `cms.tree()` walks every
page and returns `{ root, truncated }`, nested, and `nestTree(items)` nests pages read by hand ([Navigation](#navigation)). The v0 gap phase added `resolveUrl(url, { select })` (`GET /resolve?url=`:
the site picked by the URL's host, the same typed result as `resolve`; batchable too). Everything is typed by the
generated `Schema`, with no `any`:

- `select` is a typed object: `{ heading: true, author: { name: true }, hero: { preset: ["card"] }, sections: { hero:
  { headline: true }, quote: true }, seo: { title: true }, "*": true, sys: true }`. The result type is inferred: only
  the selected fields (all of them with `"*"`), a reference with a sub-selection becomes the entry (`Entry<"author",
  { name: string }, Locale> | null`), one selected with `true` stays a stub, a preset adds `presets: { card: string | null }`,
  a component field's selection names component types (unnamed ones come back with empty fields, or whole with `"*":
  true`: `sections: { "*": true, hero: { headline: true } }` is `sections{*,...hero{headline}}`), rich text that embeds
  components takes the same selection of them (`body: { factBox: { source: { name: true } } }`, the document whole and
  each embedded component's `attrs.fields` as selected), plain objects and keyed lists are projected, and rich text
  without components, links, JSON and scalars are selected whole. Unknown fields, presets and
  component types are compile errors (and `TypeError`s at runtime). On the wire it is the compact syntax with keys
  sorted (`author{name},hero:card,sections{...hero{headline},...quote{*}}`), compiled with the field kinds of the
  generated `schema`, which `createClient` then needs.
- `entries` lists one type or several in one sort and one cursor: `cms.entries(["article", "news"], { … })` is
  `GET /entries?type=article,news`. The result is a union of the types' entries, `select` takes per-type fragments
  (`"...article": { … }`) as `resolve` does, `where` takes only fields every listed type filters as the same kind, and
  `sort` only fields every one can sort on (the host refuses any field whose kind or flags differ between them). `where: { type }` narrows such a listing to some of its types and never widens it to others.
- `where` takes only `[Filterable]` fields, each with its kind's operators (text and slugs: comparisons, `startsWith`,
  `match`; numbers, dates, times, instants and enums: comparisons; decimals, booleans, references and assets:
  equality and `exists`; lists and reference lists: `contains` and `exists`), values typed by the field (an enum's
  members, ids for references), the system fields (`id` with `eq ne in nin`, `type`, `locale`, `parent`, `ancestor`, the
  timestamps) and
  `and`/`or`/`not`. `sort` takes `[Sortable]` and system fields, `-` for descending. `locale` is one of the schema's.
- A result's locales come from the schema: an entry's `locale`, a resolved route's `locale`, `sys.alternates`' keys and
  the breadcrumbs' `sys.locale` are the union of the schema's sites' locales (`LocaleOf<Sites>`), and a client bound to
  one site with `forSite(site)` (or the site named as `createClient`'s second type argument) takes that site's locales.
  A call that names another `site` takes that site's locales, and `resolveUrl` takes every locale of the schema since the
  URL picks the site; locale options on calls that may name a site accept any of the schema's locales. Without the schema
  type they are `string`; the generic parameters of `Entry`, `ResolvedEntry` and `ResolvedRoute` default to `string` so
  hand-written ones keep working, and a schema with no sites types its locales as `string`. A locale the host serves but
  the generated types don't know yet still arrives at run time. The adapters carry the same type through `resolvePage`,
  `loadPage` and `pageOf`.
- `counts` is how many entries have each value of a field ([06](06-api.md#counts)): `cms.counts("article", "tags", { where,
  limit })` is `{ items: [{ value, count }], more }`. The field is a `[Filterable]` reference, reference list, list, enum or
  boolean that every listed type has (anything else is a compile error), and `value` is typed by it: a reference's stub, with
  the target's title and URL, or the value itself.
- `batch` sends one `GET /batch?q=` with the canonical encoding (keys sorted, no whitespace), or a `POST` when the
  URL would pass `batchGetLimit` (default 4 000 characters). Names are letters, digits, `-` and `_`, not `meta` (a
  compile error too), 1 to 10 of them, and the feed isn't batchable. Each name is typed (`BatchResult<Q>`) as its query's
  result or a `BatchProblem`, and an optional entry (one spread conditionally, as `readShell` allows) as `undefined` too:
  `isProblem(value)` narrows, `unwrap(value)` returns the result or throws the `AroniaError`. The
  batch's tags reach the tag collector. A page shell is also sent as a `batch` beside `resolve` (Astro's `resolvePage` and
  `readShell`), never as side queries on `resolve` itself.
- Any other query a batch can hold whose URL would pass `batchGetLimit` (a catch-all `resolve` whose `select` has a
  fragment per page type, a long `where`) goes as a `POST /batch` of one, unwrapped: the caller gets the result, or the
  `AroniaError` with the cache tags, that its GET would have given. Like any POST it isn't stored by shared caches or
  retried, so keep a select that should be CDN-cached under the limit.
- Preview is a per-request `token` (`cms.withToken(pdp)` or `{ token }` on any call).
- The site: `cms.site(id?)` (`GET /sites/{site}`, default the client's site) and `cms.sites()` (`GET /sites`) give each
  site's locales, URL strategy, `origin` (and `origins` per locale) and `indexable` as the host configures them in this
  environment ([06](06-api.md#sites)); not batchable. A kept `sites()` answer that holds the site answers `site()` for it,
  so a front end serving several sites asks only `GET /sites` for both within the minute; that includes another public
  site a read token for one site sees in the list, where `GET /sites/{site}` with the token answers 403.
- SEO helpers: `alternateLinks(entry, { site, baseUrl, xDefault })` (hreflang links from `sys.url` and
  `sys.alternates`), `canonicalUrl(entryOrResolved, { site, baseUrl, canonical })` (a resolved route's `canonical`, else the
  page's URL; `canonical` is [one the page gives](#the-canonical-url-of-a-paged-list) instead), `sitemap(routes, { site, baseUrl })` (sitemaps.org XML with `xhtml:link` alternates from `routes`),
  `robots(site, { sitemap })` and `localeFromPath(path, site)` under the site's URL strategy. URLs are made absolute on
  the site's origin for their locale (`siteOrigin(site, locale)`: `origins[locale]`, else `origin`); an explicit
  `baseUrl` wins. A sitemap needs an origin (or `baseUrl`) and says so when there is none.

The sample's journal (its `newsPage`) and front page list the newest articles with a typed `select` (heading, summary,
date, kind and lead image).

As built (M8-C): `@aronia-cms/client/authoring` is the Authoring API client: `createAuthoringClient({ baseUrl, token,
onUnauthorized })` and `client.call("changesets.approve", { changeset, contentHash })`, one typed call per operation
of the catalog. Its types and routes (`src/authoring.gen.ts`: every operation's input and result, method, path and
path parameters) are generated from the committed OpenAPI document by `scripts/authoring-gen.mjs` (`pnpm --filter
@aronia-cms/client gen:authoring`; a test fails while the file is stale), so nothing is written twice; open values are
`JsonValue`, never `any` or `unknown`. Path parameters go into the path, the rest into the query string of a GET and the
JSON body otherwise; failures throw `AroniaError`, whose `extensions` carry a problem's extra members (`stepUp`,
`approvalPath`, `contentHash`). The review UI uses it; front ends still author through the CLI and MCP.

## Routing: one catch-all route

Every framework gets the same pattern:

1. A catch-all route calls `cms.resolve(path)`.
2. On `kind: "redirect"` it returns a redirect. On `kind: "gone"` it answers HTTP 410 with the site's not-found page (or
   a short plain HTML body where the framework can't render a prerendered not-found page at an on-demand path). On a
   404 it renders the site's not-found page.
3. On `kind: "entry"` it picks the template for `entry.type` from a **template registry** and renders it with the
   typed entry.

```ts
// shared/templates.ts
import { defineTemplates } from "@aronia-cms/react";
export const templates = defineTemplates<Schema>()({
  article: ArticlePage,      // (props: { entry: Article }) => JSX
  landingPage: LandingPage,
  homePage: HomePage,
});                          // a missing page type is a type error, unless a `fallback` is given
```

The resolve result also brings what the page head needs: `sys.alternates` for `hreflang`, the canonical URL,
breadcrumbs, SEO fields and cache tags.

### Per framework

**v0 ships the TanStack Start adapter. v1 adds Astro (built in M10-C1).** M19 adds [Razor](#the-razor-front-end-m19)
(planned), which reads in process instead of through the client. Nuxt, SvelteKit and Next.js follow after it. The framework-free
packages already work with them, so the adapters are mostly wiring.

| Framework | Catch-all | Data | Cache tags | Preview refresh |
|---|---|---|---|---|
| **TanStack Start** | `routes/$.tsx` | `loader` → a server function using `cms.resolve` | Response headers set from the tag collector | `router.invalidate()` |
| **Astro** | `pages/[...path].astro` (SSR) | Frontmatter `cms.resolve`. The content layer loader uses `routes` + `feed` for static builds. | Middleware sets headers | Full reload, or server islands refresh |
| **Nuxt** | `pages/[...slug].vue` | `useAsyncData` → `/server/api` proxy or a direct server call | Nitro route rules and headers | `refreshNuxtData()` |
| **SvelteKit** | `routes/[...path]/+page.server.ts` | `load` → `cms.resolve` | `setHeaders` | `invalidateAll()` |
| **Next.js** | `app/[[...path]]/page.tsx` | A server component | `cacheTag()` from the tag collector; `revalidateTag()` on publish | `router.refresh()` |

Each starter template ([11 DX](11-dx-testing.md#project-template)) includes this wiring, so a new project renders
seeded content on its first run.

**As built (M6-B): `@aronia-cms/tanstack-start`.** The adapter is wiring only; behaviour lives in the framework-free
packages. Its client-safe entry re-exports `@aronia-cms/react` (`RichText`, `Image`, `defineTemplates`, `PageTemplate`,
`pageHead`, `ComponentList`, `ComponentItem`, `useEditable`, `usePreview`, `usePage`, `PageProvider`) and adds `AroniaPreview` (provides the preview session and, in preview, mounts
the badge, the overlay and the bridge, whose refresh is `router.invalidate()`) and `seoHead(page, { title, description,
site, baseUrl, canonical, xDefault, noIndex, image })` (TanStack Router's `head()`: title, description, canonical, `hreflang` alternates,
absolute on the site's origin; `noindex` in preview and for a site that isn't `indexable`; the share image's `og:image`, alt,
size and `twitter:card`, a relative URL made absolute on the site's origin and an absolute one kept).
`@aronia-cms/tanstack-start/server` is for server functions and the server entry only:

- `loadPage(cms, path)` resolves for the catch-all route inside a `createServerFn` handler: it reads the preview cookie
  (checked with the CMS, `GET /preview`), resolves with the preview token in preview, throws the router's `redirect`
  and `notFound()` (with status 410 for a gone path), and sets `Cache-Tag` from a tag collector (misses included) and `Cache-Control` (`private,
  no-store` in preview; `no-store` when the server function fails with anything but a redirect or a not-found (M10-C2:
  an error is never cached for a year) or the answer is an error, whatever was set before it failed; otherwise `public, max-age=0, s-maxage=31536000, stale-while-revalidate=60`,
  since a publish purges; a [cache limit](#cache-limits), set with `cacheAtMost`, shortens it). `withRequest(cms, run)` does the same for any other server-side read (a listing beside the page); every
  server function a request calls adds its tags to the response's one `Cache-Tag` (the union, so a page purges when
  anything any of its loaders read changes), and a `private`/`no-store` `Cache-Control` set by any of them wins;
  `pathInput` checks a path sent over the wire. Server functions stay in app code (`createServerFn` is compiled by
  Start's plugin there), so a server function is one line around `loadPage`.
  A failed read is thrown without the CMS's address, since Start writes a thrown error into the page's HTML: both log the
  original on the server and throw an `AroniaError` with the same `status`, `code` and `reason` (and trace id and cache tags)
  but no detail. A `RestrictedError` passes as it is, as do the app's own errors, except one that names the CMS's host or is
  a failed `fetch`, which becomes a plain error. In development (`isDevelopment()`) the original is thrown, for the starters'
  error pages to show. Await reads inside the function: one returned as an unawaited promise is thrown as it is, and its cache
  tags are missed.
  A page shell (menus, settings: the reads around every page that need only the site and locale) is read by a root loader
  beside the page's own `loadPage` loader, both through `withRequest`, so they run in parallel; the locale comes from
  `localeFromPath` (or `localeOfRequest` on a site with a host per locale).
  Both take `deadlineMs` too (the most the reads of that call may take, in milliseconds from now: the earliest of it and
  the page view's deadline applies; `0` means no limit for that call); without `aroniaHandler` around them there is no
  page limit unless one is given.
- `aroniaHandler({ revalidateSecret, cache, purge, tagHeader, maxTags, site, contentSecurity, frameAncestors, deadlineMs, visitor })` wraps the server entry's `fetch` (`src/server.ts`): the preview
  routes, the revalidate endpoint at `/__aronia/revalidate`, then the page cache for everything else (requests in
  preview bypass it).
  `deadlineMs` (default 10 000, `0` off, capped at about 24.8 days) is the page view's one time limit: the handler starts it before the page cache, and every `loadPage`/`withRequest` of that request (through an `AsyncLocalStorage` context) gets a client with that deadline, so the site, resolve, the page's own server functions and its error render share it. A read past it throws `DeadlineError` (`unavailable`/`deadline`) without starting; the answer's `Cache-Control: no-store` and its error page are not cached, and the next request tries again. A server function that needs a client without the limit calls `client.withDeadline(null)`. In development the limit covers a cold start's first compile as well. Preview's routes and stream, statistics, the revalidate endpoint and change feeds are not page views and get no limit.
  `visitor` is the hook Astro has: `(request) => Visitor | null | undefined | Promise<…>`, asked once per request before the cache, also with a preview cookie. A signed-in visitor's request neither reads from nor fills the shared page cache, and what it names reaches `loadPage` and `withRequest` unless they name a visitor of their own. The final answer's cacheability is decided after the page renders: a valid preview is `private, no-store`; a request with a preview cookie that was refused is at least `private, max-age=0` (or `no-store` for an error); a signed-in visitor's answer is `private, max-age=0` unless it is already `private` or `no-store`; an error answer (500, 503, …) is `no-store`. A hook that throws answers 500 with `no-store`, the protective headers and a short HTML body, never the cached public page, and the app is not called.
  Without a `cache` option there is one in memory when a revalidate secret is configured, except in
  development (`isDevelopment()`: Vite's `import.meta.env.DEV`, else `NODE_ENV=development`), where a dev server, which
  `aronia dev` and the Aspire hosting give a secret, must show a changed template on the next request; a `cache` passed
  in is used there too. Left to its default without a secret outside development, the handler logs once at the first
  request that the page cache is off because `ARONIA_REVALIDATE_SECRET` isn't set, and that `cache: null` silences it
  (it never logs the secret). Vitest sets `import.meta.env.DEV`, so tests of an app get no default cache either: pass one. It
  caps the response's tag header on the way out (`maxTags`, default 200) to `s:{site}` and `x:{site}` when the union of
  the page's server functions' tags exceeds the budget; `withRequest` itself keeps the full set so the merge is
  complete. `withRequest` passes the request's resolved site to the budget in `Aronia-Site` (removed from the answer),
  and the handler's `site` option names it for pages that don't use `withRequest`, so an over-budget page whose tags
  are only `e:` tags still collapses to its site's `s:` and `x:` tags. Entering preview (`POST /__aronia/preview`) is refused (403) unless `Sec-Fetch-Site` is
  `same-origin` when the browser sends it, or a sent `Origin` names the front end's host (or `X-Forwarded-Host`), so
  another site can't put a browser into a preview of its choosing (its page can't add `X-Forwarded-Host` to a form post, and a client
  that can isn't a browser to protect); a body that isn't a form or JSON is a 400, and one over 16 KiB a 413.
  Leaving (`…/exit`) and the stream (`…/stream`) answer GET only. The token check, and the stream's start, wait at most ten seconds for the CMS
  (`timeoutMs` in `PreviewOptions`).

`defineTemplates<Schema>()({ … })` takes one template per page type; a missing one is a type error unless the registry
has a `fallback`. A template may carry `head(entry)`: `{ title?, description?, noIndex?, canonical?, image? }`, where
`pageHead` builds the head from it over `entry.sys.title`, cleans its text of stega marks and passes `noIndex`,
`canonical` and `image` on to `seoHead`; `jsonLd(entry, context)` says what the page is about
([structured data](#structured-data)). `image` is `{ url, alt?, width?, height? }` or null: `seoHead` writes it as
`og:image` (a relative URL made absolute on the site's origin, an absolute one kept; left out without an origin), with
`og:image:alt`, `og:image:width`, `og:image:height` and `twitter:card: summary_large_image`; nothing else of Open Graph is
written. `shareImageOf` gives the asset stub's URL, so `og:image` is on `Aronia:Media:BaseUrl` when it is set, an address
the public must be able to reach; without it, `og:image` is on the site's origin, where only a proxy sending
`/api/query/v1/assets` to the CMS serves it. `noIndex` only ever
adds: a page in preview, or of a site that isn't indexable, stays `noindex` whatever a template says, and a route that
passes its own preview `noIndex` keeps a template's `true` (`preview !== null || head.noIndex === true`).

**As built (M10-C1): `@aronia-cms/astro`.** The Astro adapter and its components, wiring only (behaviour stays in
`@aronia-cms/client`, `@aronia-cms/preview` and `@aronia-cms/richtext`); typed by `aronia.gen.ts` (`App.Locals.aronia` is
`AroniaLocals<Schema>`):

- **One time limit per page view:** `aroniaMiddleware(cms, { deadlineMs })` (default `DEFAULT_DEADLINE_MS`, 10 000
  ms; `0` turns it off) starts one deadline at the first middleware pass for a request and hands it to the request's
  client (`client.withDeadline`), so the site's read, the resolve, the page's own reads and the error page Astro
  renders for the same `Request` all share it (the middleware keeps it per `Request` in a `WeakMap`). A read past it
  fails with a `DeadlineError` (`unavailable`/`deadline`) without starting, and an error page's reads get only what is
  left: they never start a new wait. The page's answer is Astro's 500 with the site's `500.astro` (a prerendered page
  has no deadline: a static build isn't a page view; nor are preview's routes and stream, statistics or change feeds),
  `Cache-Control: no-store` also when the error page read nothing (and for a signed-in visitor's error page), and the
  protective headers; the page cache never keeps it, and requests waiting for the same render render their own at their
  own deadline, while the next request tries again. The site's own endpoints (which read through
  `Astro.locals.aronia.client`) keep the limit too: an endpoint that needs longer calls
  `Astro.locals.aronia.client.withDeadline(null)` (or raises the middleware's `deadlineMs`). The `visitor` hook is
  always asked, also when a preview cookie is present: a valid preview still reads its token's stack, while the hook's
  answer is what the page reads as when the preview token is refused, and it narrows how the answer may be cached. Any
  answer to a request carrying a preview cookie is never public: `private, no-store` in a valid preview, at least
  `private, max-age=0` (or `no-store`) otherwise, whatever the route's own headers or reads say. A visitor hook that
  throws renders the request's 500 page without the hook and without touching the page cache, as `500` with `no-store`
  and the protective headers, never the cached public page. In development the limit covers a cold start's first
  compile as well.
- `aroniaMiddleware(cms, { revalidateSecret, cache, purge, stream, tagHeader, maxTags })` is `src/middleware.ts`'s `onRequest`. It mounts the
  preview routes (`/__aronia/preview`, `…/exit`, `…/stream`, from `@aronia-cms/preview`) and the revalidate endpoint
  (`/__aronia/revalidate`, `createRevalidateHandler`), keeps the tag-indexed page cache (`createTagCache`; by default
  when a revalidate secret is configured and not in development, as for TanStack Start, and like TanStack Start it logs
  once at the first request when left to its default without a secret outside development, `cache: null` silencing it;
  requests in preview bypass it), and for every other
  on-demand request sets `Astro.locals.aronia`: the client bound to the request's preview token (from the HttpOnly
  cookie, checked with the CMS) and a tag collector, and the preview session. A response that read from the CMS gets
  `Cache-Tag` (failed reads included), capped to the budget (`maxTags`, default 200: `s:{site}` and `x:{site}` for
  each site named by the tags or the request's resolved site), and `Cache-Control` (`private, no-store` in preview, set on every response then;
  `no-store` for a status that isn't a page, a redirect, a not-found or gone (a 500; M10-C2), whatever the page set; otherwise TanStack
  Start's public value unless the page set `private` or `no-store`; either is shortened by a [cache limit](#cache-limits), `Astro.locals.aronia.cacheAtMost`); one that read nothing is left
  as it is, but for an error's `no-store` and the `Vary: Host` or `no-store` its site was picked with. An empty 404 is
  left to Astro's second pass (the 404 page): what the first pass read and the headers it put in
  `Astro.locals.aronia.responseHeaders` are carried into that pass, whose `Cache-Tag` holds both. HTML is read whole
  before the headers are set, so what components read while Astro streams still tags the page (`stream: true` streams,
  and then only the page's frontmatter tags it). A prerendered page gets the plain
  client. Astro 7's own route cache isn't used: its memory provider answers before middleware runs (a preview request
  would get the published page) and purges exact tags only (no `s:{site}`).
- The middleware works out the request's public URL once. Astro's `@astrojs/node` adapter builds `request.url` from the
  `Host` header only for host names matched by `security.allowedDomains`, and otherwise falls back to `localhost`; the
  `Host` header itself still arrives. The revalidate endpoint is answered before this lookup (it needs only the path).
  When Astro's URL host is a probe host (`isProbeHost`: `localhost` or an IP address) and `Host` names another host, the
  middleware takes the header's host and port on Astro's scheme; when the header's host is itself a probe host
  (`docs.localhost:3000`, a bare `localhost:<port>`) it takes it only if host and port match a configured origin of a
  served site (any locale's), and otherwise keeps Astro's URL; a header naming the same host as Astro's URL needs no
  lookup. Probe hosts compare the port exactly, an origin without one using its scheme's default port (`80` for `http`,
  `443` for `https`; the origin's scheme decides it behind a TLS proxy, not Astro's). Otherwise it keeps Astro's URL,
  which `allowedDomains` has then validated. The origins come from the client's site answer (kept a minute); after that
  the middleware uses its last known origins at once and refreshes them in the background, so only the first lookup
  waits. The first lookup waits at most a second, then takes the failed path below while the read continues in the
  background; after a failure or timeout, later lookups take that path at once for a few seconds, and an in-flight
  read still supplies the origins when it succeeds. That failed path keeps Astro's URL for the request with
  `no-store`, bypassing the page cache. That URL is used for the preview routes (GET and HEAD wrap the request with it;
  other methods keep their request so the page still reads its body, and pass the URL beside it), `siteOfRequest`, the
  page cache key and `resolvePage` (`Astro.locals.aronia.url`); an unknown host is a 404 with `no-store` on an
  indexable site, and a probe host that is no configured origin still gets the first site. The starter's
  `astro.config.mjs` sets
  `security.allowedDomains` from `ARONIA_ALLOWED_HOSTS` (comma-separated public host names, empty by default), which still
  decides Astro's own `Astro.url`, its same-origin check on form posts (entering preview) and `clientAddress` behind a
  proxy; leaving it empty is intended rather than allowing every host, since `[{}]` also trusts `X-Forwarded-Host` from
  anyone, and behind a cache keyed on `Host` one visitor could store another host's page.
- `resolvePage(Astro, { select?, shell? })` in the catch-all `src/pages/[...path].astro` (it matches `/` too; `select`
  as `resolve` takes it, so a template's expanded references come in the same request: `{ "*": true, "...post":
  { authors: { name: true } } }`): `{ kind: "page", page, preview, client }`, or `{ kind: "redirect" | "notFound", response }` to return (a redirect's status and `Location`; an empty
  404, which Astro renders with `src/pages/404.astro` in a second pass: the middleware carries the first pass's cache
  tags, its `resolvePage` response headers (`Vary: Host`, `no-store` for an address that isn't the site's) and any
  `private` or `no-store` `Cache-Control` into that pass, so the sent page carries the tags of everything read to
  make it, in both passes; a `404.astro` that fails is logged and answered with a short plain `404` and
  `Cache-Control: no-store`, without cache tags, and that answer is never cached; when `404.astro` is prerendered Astro
  serves it itself, without cache tags, and with a `Cache-Control` only in preview, for a signed-in visitor or for a host that is no site's; an empty 410 for a gone path, marked in
  `Astro.locals.aronia` so the middleware renders it with status 410 and the cache tags and headers kept:
  `src/pages/404.astro` when that page is on-demand, or a short plain HTML body when it is prerendered, since Astro has
  no supported way to rewrite an on-demand route to a prerendered one). On a page it also sets `Astro.locals.aronia.page`; a redirect
  and a 404 leave it null, and `pageOf(Astro.locals)` reads it (null where the middleware didn't run). `PageTemplate.astro`
  sets it from its `page` prop too, so a prerendered page built by the content layer has it. `defineTemplates<Schema>()({ page: { component, head } })` (one
  per page type; a missing one is a type error unless there is a `fallback`; `defineTemplates<Schema, typeof
  pageSelect>()` and `TemplateProps<Schema, "post", typeof pageSelect>` type each entry as `resolvePage`'s `select`
  returns it, as `ResolvedPage<Schema, typeof pageSelect>` types the page for a layout), `templateFor`, `pageHead`, `seoHead`
  (`{ title, description, noIndex, canonical, alternates, image? }`) and `editableFor(preview)` (`editable(entry, "heading")`,
  `editable.component(…)`: `data-aronia` in preview only).
- **The page shell** (`defineShell<Schema>()`, `readShell(Astro, shell)`): `defineShell<Schema>()(({ q, site, locale }) =>
  ({ main: q.singleton("menu", { key: "main", locale }) }))` declares the reads around every page that need only the site and
  locale ([06](06-api.md#batch)); `q` is the request's typed builder, `site` its site and `locale` the address's locale.
  `resolvePage(Astro, { shell })` starts one batch for it after reading the site and before `resolve`, without waiting for it:
  not on an unknown host, when the site couldn't be read, or when the address names no locale (an alias or an unknown host on
  a site with a host per locale; the shell is then read later). The batch uses its own tag collector; a layout calls
  `readShell(Astro, shell)` (every template that needs it does the same, getting the same answer with no second read; the
  404 page's second pass has new locals but the same request, so the 404 page makes one batch, while a 410 page's 404 makes
  a second) and `readShell` adds the answer's tags to `Astro.locals.aronia.tags` in a `finally`, a failed read's included
  (the middleware sets a page's `Cache-Tag` from that collector). A redirect that never reads the shell carries none of its
  tags, and a failed shell read whose answer no one awaits doesn't become an unhandled rejection; a `queries` function that
  throws is kept as the rejected answer, so `resolvePage` still resolves the page. The locale is the page's `route.locale`
  (never the entry's: a fallback page uses the address's locale), else the started answer's, else the address's
  (`addressLocale` in `@aronia-cms/preview`), else the site's default; a started answer in another locale is read again
  there (a percent-encoded prefix such as `/%6Eb` looks like the default locale to the address and resolves in `nb`). A
  shell whose queries are all left out gives `{ meta: { cacheTags: [] } }` without a request, and entries that are
  `undefined` are left out of the batch. Without the `shell` option `readShell` reads the batch at the layout, as before.
  One failing query is a problem under its name (`isProblem`, `unwrap`); a failing batch rejects `readShell`. Preview, the
  visitor's groups and stega come from the request's own client, so the batch sends what `resolve` does; a shell read
  belongs to its request and is never given to another. On an app serving several sites, a host that is no site's gets
  its 404 from `resolvePage` and has `Astro.locals.aronia.unknownHost` set; `readShell` throws that error, so the layout
  catches `not_found` to render the 404 page:

  ```astro
  const answer = await readShell(Astro, shell).catch((error: unknown) => {
    if (isAroniaError(error, "not_found")) return null; // a host no site has: the layout renders the 404 page
    throw error;
  });
  ```
- Components (`.astro` files the package ships): `ComponentList.astro` and `ComponentItem.astro`
  ([Component views](#component-views)), `RichText.astro` (`toHtml`'s markup, cut around embedded components,
  each rendered by its Astro component from `components`, typed with `RichTextComponents<C>`; `nodes`, typed with
  `RichTextNodes`, overrides top-level blocks, such as a code block rendered with Astro's `<Code>`; each override gets
  the node and `html`, the markup it would have had. Blocks nested in a list or quote, and marks, render as `toHtml`
  does. `richTextSegments` does the cutting), `Image.astro` (the same `<picture>` as React's, from `@aronia-cms/client`'s `pictureOf`, which `@aronia-cms/react`'s
  `Image` now renders too; like React's, it puts an editable attribute, `{...editable(entry, "hero")}`, on its `<img>`), `PageTemplate.astro`, `SeoHead.astro`, and `AroniaPreview.astro` (in preview the badge,
  the overlay and the bridge, in a `<aronia-preview>` custom element; a draft change reloads the page, so the server
  renders it again, server islands included). Astro sends a component's script to every page that renders it, so this one
  only imports the overlay, a chunk of its own, when the page has the element (checked again on `astro:page-load`, for
  the client router): visitors don't load it. Put the component in the layout: an element a script or a server island adds later, to a
  page that rendered the component without a session, isn't picked up.
- **The content layer loader** (`@aronia-cms/astro/loader`): `aroniaLoader({ client, site, types, locale, select })` in
  `src/content.config.ts`. Each entry is a page (`{id}:{locale}`: its path, locale, id, type and the resolved page,
  typed through the loader's schema and its `select` type parameter). The first load asks the change feed for `latest`
  (one request: its cursor is where the log ends now), then reads every canonical route (`routes`) and resolves each
  with the option's `select` (eight at a time), like `resolvePage`'s: the store holds what `resolve` returns for that
  select, so templates should be given the same one (`defineTemplates<Schema, typeof pageSelect>()`). An older host
  that doesn't know `latest` refuses it with `usage`, and the loader falls back to draining the feed from the start.
  Later loads read the feed since the cursor Astro
  kept: a `remove` deletes the page, an `upsert` is resolved again where the entry is now (`entry` for its URL, then
  `resolve`), and stored pages whose resolved JSON names a changed entry (a reference's stub, an ancestor in the
  breadcrumbs) are resolved again, each found by its id (`entry`), never by the path it was stored with, so a page whose
  URL moved with a parent is kept and re-pathed (M10-C2; only a page the host no longer has a URL for is dropped).
  Beside the cursor the loader keeps a fingerprint of its `select`, `types`, `locale` and the schema's hash; when it
  changes, or is missing in a store written by an older version, it logs why and reads every route again. A change
  naming more pages than a feed response holds (a parent's slug over thousands of descendants, an entry with many
  referrers) comes over several responses, and the loader follows `more` to the end (M10-D; a fake host paging three
  entries at a time is its test). A cursor the host refuses (`usage`, a database reset) starts over. A static Astro
  build over a fake Query API, built twice, is its test (the second build reads no routes). Only an older host that
  doesn't know `latest` pays to drain the feed from the start on its first build.

#### Several sites in one app

One TanStack Start or Astro app can serve several sites of a host, as [Razor](#requests) does, in Razor's order. The rule is
`@aronia-cms/preview`'s `siteOfRequest(cms, request, { site, preview })`: the adapter's `site` option (`RequestOptions.site`,
`AroniaMiddlewareOptions.site`), else the client's own (`createClient`'s `site`, or the schema's only site), else the
host's only served site (`cms.sites()`, kept a minute), else the preview token's site in preview (the `site` the preview
check, `GET /preview`, answers with), else the site one of whose origins (any locale's) is the request's host, else the
site the CMS says the host is an alias of (`resolve?url=` for the host's root: a redirect to that site's origin, kept a
minute per host). A host that is no site's is the first site's on a probe host (an IP address, `localhost`) or where that
site isn't indexable, and otherwise a 404 (`not_found`, reason `host`; `no-store`), so a proxy that rewrites `Host` shows up.
`withRequest` and `loadPage` (TanStack Start) and the middleware (Astro, into `Astro.locals.aronia.client`) bind the
request's client to that site with `cms.forSite(site)`, so a page's own reads (menus, singletons, listings, and
GraphQL documents that declare `$site`) go to its site, and `cms.site()` is its site for the head. A page whose site was picked per request varies on `Host`
(`Vary: Host`), so the page cache keeps a page per site; with a host per locale the locale is then picked within the
site as before. On Astro the request's public URL comes from the `Host` header when Astro's own URL is a probe host
(the Node adapter's `localhost` without a matching `security.allowedDomains`) and the header names a host that isn't a
probe host or is a configured origin of a served site (host and exact port, an origin without one using its scheme's
default port), so a production build picks each site by host too, and an alias on that header redirects to its origin;
a probe `Host` that is no configured origin keeps Astro's URL and the first site, as before. A failed origin read keeps
Astro's URL and marks the response `no-store`, outside the page cache. A server route outside a page's server function
(`/sitemap.xml`, `/robots.txt`) takes a client for its
request's site from `clientForRequest(cms, request)` (TanStack Start) or `Astro.locals.aronia.client`, which reads
[as a visitor who isn't signed in](#members-only-content) unless `clientForRequest`'s `visitor` names one; `sitemap` and
`robots` take the site they are given. What such a route answers differs by host, so where a shared cache may keep it it says
`Vary: Host`, and it is `no-store` where the site has no origin and its addresses come from the request. A prerendered Astro page reads the `site` option, else the client's own. A single
site app asks nothing more than before: its client has its site.

**The sample front end** (`samples/web`) and the starter (`dotnet new aronia`, `web/`) are this pattern: `src/server.ts`
mounts `aroniaHandler()`, `src/server/page.ts` is `createServerFn(…).validator(pathInput).handler(({ data }) =>
loadPage(cms, data))`, and `routes/$.tsx` (which also matches `/`) loads it, builds the head with `seoHead` and renders
`<AroniaPreview session={preview}><PageTemplate templates={templates} page={page} /></AroniaPreview>`. Templates use
`RichText`, `Image` and `useEditable` from the adapter. A production build is served with `srvx`.

#### Where the CMS is

A JavaScript front end reads the CMS's address from `ARONIA_URL`, through `aroniaUrl()`. Under a dev server and in tests under Vitest (`VITEST`; `NODE_ENV=test` alone doesn't count, since a deployed server may have it) it has a default
(`http://localhost:5180`, or the project's `--cms-port`). Anywhere else there is none: a deployment that forgot the variable says so at once rather than looking for a CMS
on its own machine.

| Front end | Building without `ARONIA_URL` | Starting the build without it |
| --- | --- | --- |
| TanStack Start | works: the build doesn't read the CMS | `aroniaHandler()` throws as the server loads, and `srvx` exits with 1 |
| Astro, rendered on demand (the starter) | works | the built server's entry says so and exits with 1 (`aronia()` in `astro.config.mjs`) |
| Astro, static | fails: the build reads the CMS | there is no server |
| Astro, mixed: rendered on demand, with prerendered pages | fails: one prerendered page is enough, since the middleware and its client are loaded for it | as rendered on demand |

An app may give its client the address another way (`createClient({ baseUrl })`). Everything that has the client then uses the client's address: Astro's middleware, and in
TanStack Start `loadPage` and `withRequest`. Two things ask for the variable as the server starts, before the client is loaded, and are told: `aroniaHandler({ baseUrl: cms.baseUrl })`,
which needs the address for the preview routes and the statistics, and Astro's integration, `aronia({ requireUrl: false })`. An Astro site without the integration starts without the
variable; if its client has no address either, every page fails with the same message in the log, since Astro loads the middleware at the first request. The Razor front end
reads in process and has no such variable.

#### Protective headers

The adapters send `nosniff`, a referrer policy and `frame-ancestors` with every page, and with the option `contentSecurity` a full
`Content-Security-Policy`, which the starters set ([09](09-security.md#a-sites-pages)). In TanStack Start the option is `aroniaHandler`'s, and the app's router takes
`ssr: routerNonce()`, which marks the router's own scripts; without that they are blocked and the page doesn't hydrate. A page is then read
whole before it is sent, not streamed. In Astro it is the integration's, `aronia({ contentSecurity })` from `@aronia-cms/astro/integration`, which sets Astro's
`security.csp`; the middleware adds the other headers. In Razor it is `RazorSiteOptions.ContentSecurity`.

Who may show the site in a frame is an option of its own, with or without that policy: `frameAncestors: ["https://partner.example.com"]` on `aroniaHandler` and
`aroniaMiddleware`, `RazorSiteOptions.FrameAncestors` in Razor. A policy the app sets on a response itself wins over both options,
except that Astro, with `contentSecurity`, writes its own over one in `Astro.response.headers`; a page there says `Astro.csp?.insertDirective("frame-ancestors 'none'")`
([09](09-security.md#a-sites-pages)).

## The Razor front end (M19)

[ADR 0031](../adr/0031-razor-front-end-reads-in-process.md), [12](12-roadmap.md#the-razor-front-end-m19). A front end for .NET teams who don't want Node: `Aronia.Razor` renders a site with static Razor components in an Aronia
host. It is supported like the TanStack Start and Astro adapters and proved by the same sample site. Headless use doesn't
change, and Razor can do nothing the Query API can't.

```razor
@* Templates/ArticleTemplate.razor *@
@inherits PageTemplate<Article>
@attribute [Include(nameof(Article.Author))]

<PageHead Title="@Entry.Heading" Description="@Entry.Summary" />
<article>
    <h1 @attributes="Edit(a => a.Heading)">@Entry.Heading</h1>
    @if (Entry.Hero is not null)
    {
        <Picture Source="Entry.Hero" Preset="card" Sizes="100vw" />
    }
    <RichTextView Value="Entry.Body" Field="body" />
    <ComponentList Items="Entry.Sections" Field="sections" />
    @if (Entry.Author?.Entry is { } author)
    {
        <AuthorCard Author="author" />
    }
</article>
```

### Templates and component views

- **A template inherits `PageTemplate<T>`, a component view `ComponentView<T>`.** That is the whole registration: one per
  routable content type and one per component type. An analyzer warns about a type without one, and a page whose
  type has no template is an error in development that names the type.
- Templates are found again on hot reload, so a template added under `dotnet watch` shows without a restart.
- **Name a template `{Type}Template.razor` and a component view `{Type}View.razor`** (`ArticleTemplate`, `QuoteView`), as
  the sample site does. A Razor component is a class named after its file, so `Templates/Article.razor` would be a class
  `Article` that hides the model's `Article` inside it (`PageTemplate<Article>` would name the component itself). Where
  that name is taken, pick another that says what the template is: the starter's model type `Page` would give
  `PageTemplate`, which is `Aronia.Razor`'s base class, so its template is `StandardPage.razor`. For the same reason,
  don't give model types the names of `Aronia.Razor`'s public types, for example its components (`PageHead`, `SiteHead`,
  `PageView`, `Picture`, `RichTextView`, `ComponentList`) or `PageTemplate`, `ComponentView`, `SiteComponent`,
  `SiteRequest`, `ShareImage` and `RichTextNode`; or write the model type with its namespace where both are imported. Templates and
  views also have members, such as `Entry`, `Value`, `Key`, `Page`, `Site`, `Request`, `UrlOf`, `ShareImageOf`, `Edit` and `JsonLd`,
  which a model type of the same name gives way to in expressions.
- **The site owns its document** (`App.razor`) and layouts. Aronia supplies the parts: the page head (title,
  description, canonical URL, `hreflang`, `noindex`, share image, [structured data](#structured-data)), `Picture`,
  `RichTextView`, `ComponentList` and the preview scripts. Scoped CSS, slots (`RenderFragment`) and injected services are Razor's own.
- **Structured data** is the same graph as the other front ends', from the same cases (`tests/fixtures/jsonld`). A template
  overrides `JsonLd` to say what its page is about, as `JsonObject`s, with the page's ids and a way to make a path absolute;
  the site's name and organization are options of the site:

  ```csharp
  protected override IEnumerable<JsonObject?> JsonLd(JsonLdContext context) =>
  [
      new() { ["@type"] = "Article", ["headline"] = Entry.Heading, ["author"] = new JsonObject { ["@type"] = "Person", ["name"] = Entry.Author?.Title } },
  ];
  ```

  Building the graph needs no Razor, only a resolved page and its canonical URL, and `EntryRead<T>` needs
  `firstPublishedAt` for it.
- `Picture` takes its formats and widths from the model's image presets, so it never asks for a transform the
  policy refuses.
- **Rendering is static.** Interactive parts are custom elements, the documented way to make an island. Nothing blocks
  Blazor's interactive modes, and nothing promises that they work with preview.

**As built (M19-B).** The package is `Aronia.Razor`, which a host installs beside `Aronia`. One call sets it up, and
`MapAronia()` maps the site with everything else:

```csharp
builder.AddAronia(cms => cms
    .UsePostgres(connectionString)
    .AddContentModel<ExampleModel>()
    .AddSite<MainSite>()
    .AddRazorSite<App>());

var app = builder.Build();
app.MapStaticAssets();
app.MapAronia();
// HEAD too: MapGet alone answers it with 405, as in any ASP.NET Core app.
app.MapMethods("/search", ["GET", "HEAD"], (string? q) => new SitePageResult<SearchPage>(new { Query = q }));
app.Run();
```

```razor
@* App.razor: the site's document *@
@inject SiteRequest Request
<!DOCTYPE html>
<html lang="@Request.Locale">
<head>
    <meta charset="utf-8" />
    <link rel="stylesheet" href="@Assets["app.css"]" />
    <SiteHead />
</head>
<body>
    <PageView DefaultLayout="typeof(MainLayout)" />
</body>
</html>
```

```razor
@* Components/QuoteView.razor *@
@inherits ComponentView<Quote>
<blockquote id="@Key" @attributes="Edit(q => q.Text)">@Value.Text</blockquote>
```

- **The document** is the component named in `AddRazorSite<App>()`. `SiteHead` shows the page's head and, in a preview, the
  overlay's script; it stands where Blazor's `HeadOutlet` would. `PageView` shows the page in its layout: the template's
  own `@layout`, else `DefaultLayout`. A host has one `App`.
- **Discovery.** `AddRazorSite` looks in `App`'s assembly and those added to `options.Assemblies`. `T` may be an interface
  (`PageTemplate<IPage>` takes every page type without a template of its own); the nearest one wins. Two for one type,
  two equally near, and an include that names no reference stop the host at startup; types nothing renders are one warning. A
  component without a view is left out of its page and logged once. `[assembly: WithoutView(typeof(Fact))]` says that a type
  needs none. The analyzer is in the package ([04](04-schema.md#analyzers), `ARN0034` and `ARN0035`).
- **Views from packages.** A package registers an assembly of component views with `AddComponentViews(assembly)` from its
  builder method, kept apart from `options.Assemblies`. A package's view renders a component type the site has no view for; a
  view in the site for the same model type replaces a package's. Two views in the site for one type stop the host at startup,
  and so do two packages' views for one type the site has no view for. The nearest model type still wins before that: a view
  for the exact type goes before a view for an interface it implements, from either source. A package brings component views
  only: a page template in its assembly stops the host at startup; abstract and open generic page template classes
  are ignored, as in the site's own assemblies. Errors name each view's assembly, and say that a view in the site replaces a
  package's. `[assembly: WithoutView(typeof(Note))]` on a package's assembly says the site draws the type inside another
  view, as on the site's assemblies. `ReadIncludes` is made from the chosen views, so a replaced view adds nothing to a
  read. The build counts a view in any referenced assembly that references `Aronia.Razor`, registered or not, and the host at
  startup goes by what is registered.
- **The request** is `SiteRequest`, which any component can inject: the site's reader, the page, its locale, the canonical
  URL, its alternates (a language menu), the preview session and `UrlOf`. A template, a component view and any component with
  `@inherits SiteComponent` have `Site`, `Page`, `UrlOf` and `Edit` as members. Write links with `UrlOf(...)`: with a host per
  locale it makes a link to another locale absolute.
- **The head.** `PageHead` takes a title, a description, `Canonical` ([a paged list's](#the-canonical-url-of-a-paged-list)), `NoIndex`, `XDefault`, `Image` and, as its content, any other tags (the
  rest of Open Graph, JSON-LD). It adds the canonical URL, `hreflang`, and `noindex` where [`seoHead`](#seo-and-i18n-helpers) does. Every
  page has one with the entry's title; the last one rendered counts, whole.
- **The share image** is `PageHead`'s `Image`, a `ShareImage` (`Url`, `Alt`, `Width`, `Height`) or null:
  `<PageHead Image="@ShareImageOf(Entry.Hero, "card")" />`. `ShareImageOf(source, preset)` is a member of templates and views (and
  of `SiteRequest`) and makes what [`shareImageOf`](#images) makes, from the same cases (`shareImages` in
  `tests/fixtures/images/cases.json`): the preset in JPEG, or in PNG when it lists PNG and not JPEG; without a preset the widest of the host's
  widths up to 1200 that the file fills, in JPEG; null for a file the host doesn't transform or a preset with neither format.
  A preset the model doesn't have throws, as in `Picture`. `PageHead` writes the tags `seoHead` does (`og:image`, its alt, width and
  height, and `twitter:card`): a relative URL is made absolute on the origin of the page's locale, an absolute one (as
  `Aronia:Media:BaseUrl` gives) is kept, and there are none for a site without an origin, in development too. A Razor host
  serves relative asset URLs itself under `/__aronia`; an absolute `Aronia:Media:BaseUrl` must be an address the public can
  reach (or a proxy must send `/api/query/v1/assets` to the CMS).
- **Structured data** is written by `SiteHead` when the page has finished rendering, so it has the title and description the
  page ended up with and what its template read on the way. `options.SiteName` and `options.Organization` are the site's parts,
  `PageTemplate<T>.JsonLd(JsonLdContext)` the template's, and `options.StructuredData = false` leaves the graph out for a site
  that writes its own. 404, error and app pages have none. The building is `JsonLdGraph` in `Aronia.Reading` (the core), which
  needs no Razor: a resolved page, its canonical URL and the site's address. `EntryRead<T>.FirstPublishedAt` came with it.
- **`Picture`** writes the markup the other adapters' `Image` does (a `<source>` per format, `srcset`, `sizes`, the size, the
  focal point as `object-position`, the asset's text alternative unless `Alt` says another, `Priority`). A preset the model
  doesn't have throws and lists those it has. There is no placeholder: no host makes one and no adapter shows one.
- **`RichTextView`** writes what `toHtml` does. `<Node>` and `<Mark>` render a kind of block or mark another way, with
  `Default` for the rest; a link mark has `NewTab`. Components in the text are rendered by their views; `Field` names the rich-text field, so that their
  fields can be edited on the page. There is no raw HTML: all text and attributes are encoded, and a link with an unsafe URL is its text.
- **Encoding.** Letters outside ASCII are written as they are (å, not a character reference). Characters outside Unicode's
  first plane, emoji among them, are written as references, which browsers show the same.
- **Missing templates.** A page whose type has no template is an exception that names the type and the class to add, in
  development. Elsewhere it is the site's error page, logged once per type.
- **Static files.** Use `MapStaticAssets()`. `@Assets["app.css"]` then gives a file's fingerprinted URL, from the root, since a
  page may be at any depth. `UseStaticFiles()` skips a request an endpoint matched, and the site's endpoint
  matches every path, so it has to come before an explicit `UseRouting()`.

### Reading

Reads go through the query engine in process, under the request's site, locale, visitor and preview stack. There is no
HTTP client for .NET.

- **References carry what was read** ([04](04-schema.md#what-references-carry-when-read-m19)): `Entry.Author.Title` and
  `.Url` are always there for a live reference, `Entry.Author.Entry` when the template includes it.
- **`[Include]`** on a template or component view names the references to read whole. `[Include("Author", "Company")]` goes
  a level deeper. The analyzer reports a name the type doesn't have. Reading an `Entry` that wasn't included
  throws, naming the include to add; a reference that was included and isn't live is `null`.
- **An instance has what its visitor may read.** A field or computed value whose `[Visibility]` doesn't admit the visitor is `null`, or an
  empty list, in a template's `Entry`, a query's entries and an included reference's, so `@if (Entry.MemberTeaser is { } teaser)` is all a page
  needs. The page of a visitor with groups is `private`; the one without the value may be kept by any cache. `[RequiresPermission]` and
  `[PersonalData]` hide nothing from a site's visitors, on a field or a computed value: use `[Visibility]` for that
  ([04](04-schema.md#computed-values-rules)).
- **A small typed query** reads lists:

  ```csharp
  var guides = await Site.Query<Article>()
      .Where(a => a.Kind, ArticleKind.Guide)
      .OrderByDescending(a => a.PublishedOn)
      .Take(3)
      .ToListAsync();
  ```

  It offers only what the engine supports (`[Filterable]` and `[Sortable]` fields, the operators in
  [06](06-api.md), the engine's limits), works in a preview and adds its cache tags to the page. A filter or sort the
  engine would refuse is a build error (`ARN0038`, [04](04-schema.md#analyzers)). The EF Core bridge
  ([10](10-platform.md#ef-core-beside-aronia)) reads published content only, so it isn't the way a template reads.

**As built (M19-A).** Reading isn't tied to Razor, so it is in `Aronia.Core` (`Aronia.Reading`), and every host registers it.
`Aronia.Razor` starts with M19-B and adds the rendering. Any ASP.NET Core code can read this way:

```csharp
using Aronia.Reading;

app.MapGet("/latest", async (SiteReaders sites, CancellationToken ct) =>
{
    var site = await sites.OpenAsync(new ReadRequest { Site = "main", Locale = "en" }, cancellationToken: ct);
    var guides = await site.Query<Article>()
        .Where(a => a.Kind, ArticleKind.Guide)
        .Where(a => a.PublishedOn, Is.AtLeast, new DateOnly(2027, 1, 1))
        .OrderByDescending(a => a.PublishedOn)
        .Include(nameof(Article.Author))
        .Take(3)
        .ToListAsync(ct);
    return guides.Select(g => new { g.Url, g.Entry.Heading, Author = g.Entry.Author.Entry?.Name });
});
```

- **The scope.** `SiteReaders.OpenAsync(ReadRequest, ReadIncludes)` makes a `SiteReader` for one request. The request names
  the site, the locale, the visitor's groups and a preview token. Groups are trusted as given (the caller has checked the
  visitor); a preview token is checked as the Query API checks it. `ReadScopes` makes the scope for the Query API's endpoints
  too, so there is one definition of what a token or a group may read.
- **Reads.** `ResolveAsync(path)` returns a `ResolvedPage`, a `ResolvedRedirect`, a `ResolvedGone` (410, with its locale) or a `ResolvedNothing` (with `Gone` for route history's 404). A path that
  is already decoded goes in as a `RequestedPath`, so that a prefix redirect keeps the rest as the visitor wrote it.
  `EntryAsync<T>(id, include: ["Author.Company"])`, `EntriesAsync<T>(ids, include)`, `SingletonAsync<T>(key)` and `Query<T>()` read
  the rest. `T` is a content type or an interface; an entry of another type is `null`. `EntriesAsync` reads entries by id, a query
  (`where[id][in]`) per 100 and up to a page of the tree (500), in the order given, for the pages a `TreeAsync` found or entries chosen elsewhere: one that isn't live,
  is of another type or that the reader isn't admitted to is left out, as a list leaves it out, and each id's `e:` tag is kept. After a path is resolved, later reads are in its locale unless the
  request named one.
- **Reads at once.** A `SiteReader` may be used by several reads at the same time, so those that don't need each other's
  answers needn't wait for each other. A layout that shows the settings and two menus:

  ```razor
  @code {
      private SiteSettings? _settings;
      private Menu? _main, _footer;

      protected override async Task OnInitializedAsync()
      {
          var settings = Request.Site.SingletonAsync<SiteSettings>();
          var main = Request.Site.SingletonAsync<Menu>("main");
          var footer = Request.Site.SingletonAsync<Menu>("footer");
          await Task.WhenAll(settings, main, footer);
          (_settings, _main, _footer) = ((await settings)?.Entry, (await main)?.Entry, (await footer)?.Entry);
      }
  }
  ```

  Await every read that was started: `Task.WhenAll` also waits for the others when one fails. `ResolveAsync` sets the locale of the
  reads after it, so it is awaited before any other starts (a template's and a layout's reads always come after it). Cache tags
  are in ordinal order, whichever read ends first. Components beside each other already read at once, as Blazor
  doesn't wait for one before it starts the next. Each read takes one connection at a time and never waits for a second while it holds one, so a small
  pool makes reads wait their turn, not stop.
- **Results are `EntryRead<T>`**: `Entry` is the model's type, and beside it are the id, title, URL, alternates, locale
  and times, which no model type has a property for. A list is `IReadOnlyList<EntryRead<T>>`, not a list of `T`. Its `Document`
  is the entry as the Query API returns it; the model's rich text renders from it without a copy, so it is read-only.
- **Cache tags** of everything read collect in `SiteReader.CacheTags`, misses included, and `Personal` says whether a response
  made from the reads must stay out of shared caches.
- **The query** has `Where(field, value)` (a `null` finds entries without one), `Where(field, Is.AtLeast, value)`, `WhereIn`,
  `WhereContains`, `WhereExists`, `OrderBy`, `OrderByDescending`, `Include`, `Take` and `WithTotal`. System fields are named by key
  (`.Where("parent", id)`, `.WhereIn("id", ids)`, `.OrderByDescending("publishedAt")`): `parent` finds a page's children, `ancestor`
  (`.Where("ancestor", id)`) every page below it at any depth. A list in a locale with a fallback chain also has the
  entries served from the chain's other locales (in their locale, `EntryRead<T>.Locale`), as the Query API's listings
  do ([06](06-api.md#query-api)); `.Where("locale", locale)` keeps only those that have content in the locale itself. Without `Take` it reads the Query API's
  default page of 50, and at most 500. `ToPageAsync` also returns `Next`, the engine's cursor, which `After(cursor)` takes to
  read the page that follows, published or in a preview (M19-B), and with `WithTotal()` the number of entries the query matches
  on every page (`EntryPage<T>.Total`, the Query API's `count=exact`: one more query). The engine refuses what it can't do, with the Query API's own problems.
- **Typed projection** (preview): `Select(d => new { d.Summary, d.Heading })` projects a query to only what the selector
  touches; a bare member expression (`Select(d => d.Summary)`) works too. It returns `EntryValue<TResult>`: `Value` plus
  the entry's `Id`, `Type`, `Title`, `Url`, `UrlLocale`, `Alternates`, `Locale`, `RequestedLocale`, the times and the cut
  `Document`, as `EntryRead<T>` has them. `ToPageAsync` returns `EntryValuePage<TResult>` (`Items`, `Next`, `Total`);
  `Select` can come before or after `Where`, `OrderBy`, `Include`, `Take`, `After` and `WithTotal`, and filters and sorts
  may name fields the typed projection doesn't select (they still run in the engine on the whole document). The
  selector may traverse plain objects, components and references (`d.Author.Entry!.Name` selects `author{name}`,
  `d.Credits.Publisher!.Entry!.Name`, `d.Parts[0].Value` with a cast), and call methods on field values
  (`d.Body.ToPlainText()` selects `body`). A reference stays a stub unless the selector reads through `Entry` or the query
  names it in `Include`; `Include("Author")` adds the reference whole to the selection even when the selector didn't name
  it, while `Value` still exposes only what the selector returns. Over an interface or several returned types, the same
  member names become a per-type selection; the reader's declared component-view `ReadIncludes` apply to the components
  a typed projection returns too. A computed property is read from its stored published value, the same value REST and
  GraphQL return; only the computed field and what the selector touches are selected (visible fields are kept as
  **computed inputs** only when a pending plan hasn't stored the new computed key yet, so its getter can fall back,
  and are trimmed from the returned `Document`; visible fields an `Include` returns whole stay in it). The selection
  also goes to storage as a per-type cut (`DocumentFieldCut`, docs/spec/05-storage.md), so a typed listing, entry,
  resolve, tree or search read sends only the selected stored keys and computed values; a reference expanded whole
  stays whole there and is cut by the shaper. A field the
  reader isn't shown is never named or read as an input, put in the model or written to the document; those inputs
  don't make the answer restricted, only returned fields (and `where`/`sort`/counts on a field with a visibility) do,
  so a projected computed value is as cacheable as REST's `select` of the same key. A computed value isn't
  restricted by the visibility of its inputs, only by its own ([04](04-schema.md#computed-values-rules)): a projection
  reads one its rule doesn't admit the reader to as null (an empty list for a list, a value type's default), never from the getter.
  The selector is parsed, checked and compiled once per structural expression shape in a bounded cache (literal
  constants and their types are part of the key); captured closure values are parameters of the cached delegate, so
  each call supplies its own captures without recompiling. The selector may chain LINQ operators that keep or return
  modeled elements (`Where`, `OrderBy`, `Select`, `SelectMany`, `First`, `ToList` and their kinds), and scalar
  aggregates over them (`Any`, `Count`, `Sum`, `Min`, `Max`); operators that combine or regroup model-bearing
  collections (`GroupBy`, `ToDictionary`/`ToLookup`, `Aggregate`, `Concat`, `Union`/`Intersect`/`Except` and their `By`
  forms, `Join`/`GroupJoin`, `Zip`, `Chunk`) aren't supported. An expression that can't say what it reads throws an
  `ArgumentException` naming the member, method or path: returning or passing the entry itself (`d => d`, `new { d }`,
  `Helper(d)`), calling a method on the entry or on a referenced/component model, passing a model-bearing value (an
  entry, reference, component, collection or container of them) to a helper, coalescing or switching on a model-bearing
  value, or using a model-collection operator outside those above.
- **Counts** are `CountByAsync(field, limit)` on a query: `Site.Query<Post>().CountByAsync(p => p.Tags)` is how many of the
  query's entries have each tag, the largest counts first ([06](06-api.md#counts)), as `ValueCounts<T>`: `Items` (`Value` and
  `Count`) and `More`. The field is a `[Filterable]` reference, reference list, list, enum or boolean. The query's filters hold;
  its sort, `Take`, `After` and `Include` don't apply. A reference has its target's `Title` and `Url`, enough for a tag cloud;
  its `Entry` isn't read, and asking for it throws `NotIncludedException`. An enum member the code no longer has is left out.
- **Search** (0.1.0-preview.6) is `Search<T>(text)`: the Query API's [search](06-api.md#search) of the entries of a type or
  an interface in the locale, with `AsYouType()` (`prefix=true`), `WithSnippets()`, `Include`, `Take` (1 to 50, 20
  without it), `After(cursor)`, `ToListAsync` and `ToPageAsync`. A hit is a `SearchHit<T>`: the `EntryRead<T>`, and with
  snippets the excerpt (`Snippet`), its matches as `Range`s (`hit.Snippet[match]`) and the `SnippetSection` above the
  first match (field, the heading's position among the field's top-level headings, text and level), for a link to
  that heading's anchor. Its cache tags are the Query API's (`e:` per hit, `l:` per searched type).
  `Select(p => new { p.Summary })` projects the hits as it does a list's entries, by the same rules, before or after the other
  options: a `SearchValue<TResult>` has the same snippet, matches and section, and `Entry`, an `EntryValue<TResult>` (title, URL and
  the selector's `Value`). A result list that shows titles, addresses and snippets selects one short field and leaves the hits' long
  texts unread; matching, ranking and snippets go by all of an entry's searchable text whatever is selected.
- **The tree** (M19-B) is `TreeAsync(root, depth, limit, after)`: the Query API's [walk](06-api.md#trees) of a page and the
  pages below it, in the editors' order, as `TreeItem`s (id, type, title, URL, depth and whether there are pages below).
- **Plain text** (M19-B): `RichText.ToPlainText()` is `toPlainText` of `@aronia-cms/richtext`, for a description or an excerpt.
- **Includes.** `ReadIncludes.From(...)` gathers the `[Include]`s of templates and component views. They become the
  engine's selection, the one the Query API's `select` makes:
  - A template's includes apply to the page that was resolved. A read by id, a singleton and a query name their own.
  - A component view's apply to its components in whatever was asked for, nested and shared ones too. They don't apply inside
    an *included* entry: a longer path names those, so a read never grows past what the template says.
  - A path goes through plain objects and components (`[Include("Seo", "Publisher")]`), at most three references deep;
    a path into a component reads that component whole, with the named reference expanded inside it.
  - `SiteReaders.Check` finds a path that names no reference at startup; a read with one throws too. Assets and links need no
    include.
  - Includes reach the components embedded in rich text too (M19-B; the engine expands their references for every API,
    [06](06-api.md)).
  - What declared includes come to is worked out and checked once per site, schema and read, and shared by requests, so a
    component view's include costs nothing in a model with many containers (M19-B: with twelve component types that hold each
    other, 4.6 ms per page before and under 0.1 ms after; the first read went from 40 ms to 3 ms).

### Requests

- One catch-all endpoint resolves the path and renders the template, the redirect, or the site's 404 and error pages.
  The host's and the app's own endpoints go first. `sitemap.xml` and `robots.txt` come with it, and a host per locale
  works as in the other adapters.
- **Preview** uses the same handshake, slots, stega marks and overlay as the other front ends (`/__aronia/*`), so the
  admin's preview pane and editing on the page work unchanged, on the same origin or another.
- **Caching:** pages send the cache tags and `Cache-Control` the other adapters send, so a CDN is purged by the same
  webhooks. A site without a CDN can keep its pages in the host's memory instead ([below](#the-page-cache)).
- **Visitors:** one hook maps the request's ASP.NET Core user to the visibility groups they may read. A page read for a
  visitor with groups is `private` and never cached publicly. Signing visitors in is the app's own ASP.NET Core code.
- **Forms** are ordinary ASP.NET Core endpoints in the app, with a documented example.
- **Page endpoints** answer below a page of a type (a feed, a fragment, JSON) with the page's preview, visibility, redirects and
  cache tags ([below](#page-endpoints)).

**As built (M19-B).**

- **Order.** The site's endpoints come after every other endpoint of the app, whichever was mapped first: `sitemap.xml` and
  `robots.txt`, then every other path. An app that maps its own `/sitemap.xml` gets its own. Pages answer `GET` and `HEAD`. Where
  the site has no page and the app has an endpoint for other methods, the answer is ASP.NET Core's 405 with `Allow`; a page and the
  endpoint its form posts to can share an address. A path below `/api/authoring`, `/api/query` or `/__aronia` that nothing answers is the API's 404, never a page. The site's
  endpoints count against the `query` rate-limit policy.
- **Which site and locale.** The rules are [`resolveOfRequest`](#per-framework)'s and [`siteOfRequest`](#several-sites-in-one-app)'s. A host that serves several sites renders the
  one in `options.Site`, else a preview token's, else the one whose host name the request came to. An alias gets a permanent
  redirect to the origin. On a site whose paths name the locale every other host name shows the page, and its canonical URL names
  the origin. With a host per locale, or several sites in one host, a host name that is nobody's is a 404 where the site is
  indexable, and a page with `noindex` and `no-store` where it isn't; an IP address or `localhost` always gets such a page, for
  health checks. A path that
  isn't found is still in its path's locale, so the 404 page speaks it.
- **One time limit per page view:** `RazorSiteOptions.PageTimeout` (default 10 seconds; `TimeSpan.Zero` turns it off;
  a value too large for a timer is capped at about 49.7 days) is the most a page view may take. Every read the page
  makes shares it (the preview check, the site scope, the resolve, the page cache's wait, and the template's, layout's
  and component views' own reads through `SiteReader`, including a search): a read past it fails at once without
  starting, and a read still waiting is given up on. The visitor gets the site's error page with status 503,
  `Retry-After: 1`, `Cache-Control: no-store` and the protective headers, and nothing is kept by the page cache; the
  next request tries again. The error is `Aronia.Reading.PageTimeoutException`, which derives from `TimeoutException`,
  not `OperationCanceledException`, so Blazor does not take it for a cancelled component: a template, layout or
  component whose own read hangs answers the error page, never a half-rendered 200. Once the page's limit has expired
  by the time rendering ends, the answer is the 503 error page whoever's read it was: a template that catches the
  exception itself and goes on, or an app's own read given `SiteRequest.CancellationToken` whose cancellation Blazor
  ignores, still gets the 503 and its page is never kept. A visitor who leaves is never logged as a failed page, also
  at the limit's moment: the reader's waits end when they leave (with or without a token), and a `PageTimeoutException`
  once the request is aborted is not handled as a failure.
  `SiteRequest.CancellationToken` is the page view's token, cancelled when the limit runs out or the visitor leaves;
  pass it to the app's own reads to ask them to stop, but stopping is cooperative (a plain Npgsql read given it can
  outlive the limit, as Npgsql waits for a cancellation request or its own command timeout), while the site's own
  answer is bounded by the limit because the site's reads stop waiting at it. A page for a request that carries a preview cookie
  is never public: `private, no-store` for a valid preview, at least `private, max-age=0` for a refused one, and it
  never reads from or fills the page cache. Preview's routes and stream, the sitemap, robots.txt and statistics are
  not page views and are not limited by it. A database call already started may go on after the answer; the visitor
  never waits for it. In development the limit also covers time paused in a debugger.
- **404 and error pages** are components with `@inherits NotFoundTemplate` (`Gone` says something was there once; a
  manual redirect's 410 renders it with status 410) and
  `@inherits ErrorTemplate` (`TraceId`), in the site's document and layout. `NavigationManager.NotFound()` in a template gives
  the 404 page, and so does a list's cursor that no longer works. In development an exception goes to ASP.NET Core's exception
  page; elsewhere the error page is a 500 with `no-store`, or a 503 with `Retry-After` while the database is out of reach or the page view ran out of its time. It is in
  the locale the path names, and its layout should read nothing, as reading may be what failed. When it fails too, or there is
  none, the visitor gets a line of text. `sitemap.xml`, `robots.txt` and the preview routes fail with the same statuses and headers, in plain text.
- **A page of the app's own** (search, a form's answer) is an endpoint that returns `SitePageResult<TComponent>`: the component
  in the site's document, able to read the site as a template does (or alone, with `SiteFragmentResult<TComponent>`). It is `no-store` unless the endpoint sets `Cache-Control`, and so is
  the 404 or redirect it may turn into. Read with a visitor's groups it is `private, max-age=0` where the endpoint's `Cache-Control` lets others keep it, so an
  endpoint can set `public` for the visitors who aren't signed in. Like the site's other pages it is a 404 on the CMS's host name where the site has
  [another](02-architecture.md#one-process-two-host-names-m19).
- **Whole pages.** A page is rendered before anything is sent, so the cache tags of every read are in its headers and a
  failure halfway is an error page.
- **Cache limits.** `CacheAtMost` shortens what follows ([cache limits](#cache-limits)).
- **Caching.** `Cache-Tag` holds the tags of every read, trimmed as the Query API trims them. `Cache-Control` is
  `options.CacheControl`, by default `public, max-age=0, s-maxage=31536000, stale-while-revalidate=60`, for pages, redirects,
  404s and 410s; `private, max-age=0` for anything read with a visitor's groups (a page, a page of the app's own, a fragment, a page endpoint), whatever `Cache-Control` the app or a
  template set, unless that is `private` or `no-store` itself; `private, no-store` in a preview; `no-store` for errors
  and host names that aren't the site's, and for a page where a template caught a read that threw anything but a `badCursor`
  refusal (the page is never kept then and has no `ETag`). What a template sets as `private` or `no-store` stays, also when it then finds nothing. This is `Cache-Control` as
  it is when the answer is made: what the app sets for a CDN alone (`CDN-Cache-Control`, `Surrogate-Control`) or in its own `OnStarting` is the app's to keep right. Only an answer
  with a cache tag is kept, since nothing else would purge it. `NavigateTo` on the site's own host is sent as a path. `Vary` has `Host` when the host name
  picked the site (a host serving several sites without `options.Site`, as the adapters do) or the locale (a host per locale), and
  `Cookie` when the visitor hook is set; a host serving one site with paths that name the locale sends no `Vary: Host`.
- **A page the browser has already** isn't sent again. A page (200) carries an `ETag` of its finished HTML, and a `GET` or `HEAD` whose `If-None-Match` names it
  gets a 304 with the same headers and no body. The page is still rendered; only sending it is saved. The tag is weak (`W/"…"`), since a proxy or the app may compress
  the page. There is none in a preview, with `no-store`, on an answer that sets a cookie, or from a page endpoint; one the app sets itself stays.
- **Visitors.** `options.VisitorGroups` is a function of the `HttpContext`: the groups of the signed-in user, an empty list for
  one in none, `null` for a visitor who isn't signed in. It isn't asked in a preview.
- **`sitemap.xml`** lists each locale's pages with their alternates and last change, or the request host's locale with a host
  per locale. `options.HiddenFromSearch` names the entries an editor hid, asked once per locale; a page that is hidden in one
  locale isn't another's alternate either. If a `HiddenFromSearch` callback catches a read that failed, the sitemap is sent
  `no-store`; so is it from a host that a newer model has left behind. It holds 50 000 URLs, the format's limit, and logs a
  warning over that. **`robots.txt`** refuses everything where the site isn't indexable. In a
  preview both are `private, no-store`, as the pages are.
- **Preview.** The routes are `/__aronia/preview`, its `exit` and `stream`, with the cookies, slots and admin-origin check of
  `handlePreviewRequest`; the token is checked in process. Values carry [stega marks](#stega) only in the admin's pane, and only
  in the page's text and the attributes the overlay reads (`alt`, `title`, `aria-label`): they are taken out of the head,
  other attributes, scripts and styles as the page is sent. A value a template
  compares is marked all the same there, so compare ids and enums, or use `[Stega(false)]`. `Edit(a => a.Heading)` gives an element its
  address outright, `Edit(item, a => a.Heading)` for an entry from a list or a singleton. In a component view, `Edit` addresses an
  embedded component's field at its place in the page (`sections[k:7Hq2].text`, given `ComponentList`'s or `ComponentItem`'s
  `Field`) and a shared component's in its own entry, from its root (`{id}:{locale}:text`, in the locale its document was read
  in), wherever it is placed. After a draft change the overlay loads the
  page again in the same slot, as with Astro. In the pane the response allows the admin's origin in `frame-ancestors` and drops
  `X-Frame-Options`. An app that sends a `frame-ancestors` of its own must name `SiteRequest.Preview.AdminOrigin` in it
  ([09](09-security.md#a-sites-pages)).
- **The overlay's script** is `@aronia-cms/preview`'s, built by `packages/razor` and embedded in `Aronia.Razor` when that is built or packed
  ([02](02-architecture.md#net-nuget)). A site that uses the package needs no Node.

Three small differences from the other adapters: a path with a slash at its end shows the page, whose canonical URL has none
(TanStack Start and Astro redirect or not by their own settings); a redirect within a site whose locales share an origin is
sent as a path, not an absolute URL; and there is no `Aronia-Origin` header, which is for the adapters' own page cache.

**The sample site** (`samples/Example.Razor`) is `samples/web` in Razor: one host with the CMS, the admin and the site, over the
same model, content and database as `samples/Example.Cms`. The two sites look the same, and `scripts/e2e-razor.sh` compares what
they say and drives the admin's preview pane on this one ([11](11-dx-testing.md#the-razor-front-end)). It is written to be read:
`App.razor`, then `Layouts`, `Templates` (a component per page type) and `Components`.

The host works out the preview URL the admin's pane and preview links open: its own preview route on the site's origin, or, when the
site has no origin, on the CMS's address (`Aronia:Admin:Origin`, else wherever the admin was opened). `Aronia:Sites:{site}:PreviewUrl`
overrides it ([03](03-content-model.md#sites)). When the site and the admin have
host names of their own, the preview trusts the admin's origin by `Aronia:Admin:Origin`, else `Aronia:Identity:Issuer`.

**The starter** is `dotnet new aronia --frontend razor` ([11](11-dx-testing.md#project-template)): the templates, the layout and the
styles are in the host's project, with no `web/` folder and no Node. `--starter blog` writes a finished blog the same way: lists with
cursor paging, a search page, a feed and a component inside rich text, each in a file of its own to copy from. The same blog comes with
TanStack Start and Astro. Its posts open in the admin in [write mode](13-admin.md#write-mode), and its model is labelled in English and Norwegian.

### Visitors who sign in

Signing visitors in is the app's own ASP.NET Core code: a cookie, an OpenID Connect provider, anything that gives a
`ClaimsPrincipal`. The site only asks which [visibility groups](09-security.md#who-can-read-published-content) the visitor is in.

```csharp example=visitor-services
// How visitors sign in is the app's own, under a name of its own: the CMS's editors are signed in another way.
services.AddAuthentication().AddCookie("Visitors", cookie => cookie.LoginPath = "/sign-in");
```

```csharp example=visitor-groups
.AddRazorSite<App>(site =>
{
    site.VisitorGroups = async context =>
    {
        // Null is a visitor who isn't signed in: they get the public pages, which caches may keep.
        var visitor = await context.AuthenticateAsync("Visitors");
        return visitor.Principal?.FindAll("group").Select(claim => claim.Value).ToList();
    };
    // A members-only page they aren't admitted to: the scheme's Challenge (its sign-in page) or Forbid.
    site.VisitorScheme = "Visitors";
})
```

Pages read with groups are `private`, and every page says `Vary: Cookie`. The groups are trusted as the hook gives them, so take them
from the sign-in and never from the request.

*As built (M20-A)* ([09](09-security.md#visibility-m20)): a page the visitor isn't admitted to is `restricted`, and the
site answers it with ASP.NET Core's `Challenge` (sign in) when the visitor isn't signed in and `Forbid` otherwise, through
`site.VisitorScheme`; without one it answers a plain `401` or `403` (never the app's default scheme, which may be the CMS's
own sign-in). `site.OnRestricted(context, restricted)` answers it instead (the status is set before it runs, and
`restricted` has `SignedIn` and `Visibility`). Either way the answer is `private, no-store`, or a `private` that `OnRestricted` sets. The groups the hook returns
are checked against the model's declared groups when it declares any.

### Forms

A form is an ordinary endpoint. Its page is one too, in the site's document and layout:

```razor example=ContactPage.razor
@inherits SiteComponent
<PageTitle>Contact us</PageTitle>
<h1>Contact us</h1>
@if (Sent)
{
    <p role="status">Thank you. We answer by email.</p>
}
else
{
    <form method="post" action="/contact">
        <AntiforgeryToken />
        <label>Your email <input type="email" name="email" value="@Email" required aria-describedby="problem" /></label>
        <p id="problem" role="alert">@Problem</p>
        <label>Message <textarea name="message" required>@Message</textarea></label>
        <button>Send</button>
    </form>
}

@code {
    [Parameter] public bool Sent { get; set; }
    [Parameter] public string? Email { get; set; }
    [Parameter] public string? Message { get; set; }
    [Parameter] public string? Problem { get; set; }
}
```

```csharp example=form
app.UseAntiforgery();
app.MapMethods("/contact", ["GET", "HEAD"], (bool sent = false) => new SitePageResult<ContactPage>(new { Sent = sent }));
app.MapPost("/contact", IResult ([FromForm] string email, [FromForm] string message, Inbox inbox) =>
{
    if (!email.Contains('@', StringComparison.Ordinal))
    {
        return new SitePageResult<ContactPage>(new { Email = email, Message = message, Problem = "Write an email address we can answer." }, StatusCodes.Status422UnprocessableEntity);
    }
    inbox.Messages.Add((email, message));
    return Results.LocalRedirect("/contact?sent=true");
});
```

`AntiforgeryToken` (in `Microsoft.AspNetCore.Components.Forms`) writes the hidden field, and `UseAntiforgery()` refuses a post without it. The component can stand in a template or a
component view just as well: the token is one visitor's, so ASP.NET Core makes that page `no-store` and the site keeps it so. Put such a
form on a page of its own where the page is read a lot. The token is protected with Data Protection keys from the database, which
a [site-only host](02-architecture.md#a-database-user-that-may-only-read) reads and never makes.

### Page endpoints

A page answers at its own path only. A **page endpoint** answers at `{page}/{name}` for every page of a type: a feed at
`/en/blog/feed.xml`, a fragment that a script loads at `/en/blog/more?after=…`, a calendar, JSON. It is the same as
`[...path]/rss.ts` with `resolvePage` in Astro. It stores nothing: it isn't a [route](../../GLOSSARY.md), and only a front end knows it.

```csharp example=page-endpoints
// The front page's feed, at /en/feed.xml: its links absolute, as feed readers need them.
app.MapPageEndpoint<Home>("feed.xml", async (SitePage<Home> home) =>
{
    var stories = await home.Site.Query<Story>().OrderBy(s => s.Rank).Take(20).ToListAsync();
    var feed = new XElement("rss", new XAttribute("version", "2.0"), new XElement("channel",
        new XElement("title", home.Entry.Heading),
        new XElement("link", home.Request.AbsoluteUrl(home.Request.UrlOf(home.Resolved.Page))),
        stories.Select(story => new XElement("item",
            new XElement("title", story.Entry.Heading),
            new XElement("link", home.Request.AbsoluteUrl(home.Request.UrlOf(story)))))));
    return Results.Text(feed.ToString(), "application/rss+xml; charset=utf-8");
});
// More of the front page's stories, at /en/more?after=…: a fragment its script loads.
app.MapPageEndpoint<Home>("more", (string? after) => new SiteFragmentResult<MoreStories>(new { After = after }));
```

```razor example=MoreStories.razor
@inherits SiteComponent
@* Rendered alone: no document, no layout. The front page's script adds it to its list. *@
@foreach (var story in _stories?.Items ?? [])
{
    <li><a href="@UrlOf(story)" @attributes="Edit(story, s => s.Heading)">@story.Entry.Heading</a></li>
}
@if (_stories?.Next is { } next)
{
    <li><a rel="next" href="@Request.EndpointUrl("more")?after=@Uri.EscapeDataString(next)">More stories</a></li>
}

@code {
    private EntryPage<Story>? _stories;

    [Parameter]
    public string? After { get; set; }

    protected override async Task OnInitializedAsync()
    {
        var stories = Site.Query<Story>().OrderBy(s => s.Rank).Take(10);
        // A cursor nobody gave out is the site's 404 page.
        _stories = await (After is null ? stories : stories.After(After)).ToPageAsync();
    }
}
```

**As built.**

- **Mapping.** `app.MapPageEndpoint<TPage>(name, handler)`, for a page type or an interface page types have; one mapped for the type
  itself comes before one for an interface. The handler is a minimal API's: it takes a `SitePage<TPage>` (the entry with its
  template's includes, `Resolved`, `Site`, `Request`, `Name`), the query and services, and returns what an endpoint returns. It
  answers `GET` and `HEAD`. It runs inside the site's own endpoint, so a route group's prefix and conventions don't apply to it, and it
  is as visible as its page: authorization attributes on the handler are refused, and anything more is the handler's to check.
- **Where it answers.** Only where no page is at the path: the path's last segment names an endpoint, and its parent is a page of a
  type that has it. A page at the path comes first. A slug never has a dot, so a name with one (`feed.xml`) can't be a child page's;
  a child page named like one without (`more`) hides it. A path with a slash at its end names none.
- **The parent's rules.** It reads as the page's path does: the preview, the visitor's groups and the host name. Where the parent is
  a redirect, it redirects to the target with the name after it, whatever the target's type (a target without the endpoint is a 404 there). Where the parent is members-only, the visitor gets the page's
  answer (the visitors' scheme, or `OnRestricted`). Anything else is the site's 404 page, and so is a handler's 404 without a
  body, or `NavigationManager.NotFound()` in what it renders.
- **The response** is held until the handler returns, like a page, and has the headers a page has: the cache tags of what the
  page and the handler read, `Cache-Control` (a `private` or `no-store` the handler sets stays), `Vary`, and in a preview
  `private, no-store`. A failure is the site's error page.
- **Stega marks** are off in a page endpoint, also in the admin's pane: a mark in a feed or JSON is junk. `Edit(…)` still gives
  a fragment's elements their addresses there.
- **What it returns.** `SiteFragmentResult<TComponent>` renders a component alone, without the document, its layout, the head or
  structured data, reading the site as a template does; an endpoint of the app's own may return one too (`no-store` there, as
  `SitePageResult`). `SitePageResult<TComponent>` renders one in the site's document: its canonical URL and `hreflang` links are
  the page's with the name after them, and it has no structured data, which describes the page at its own address. Anything
  else (`Results.Text`, an object as JSON) is the handler's.
- **Links.** `Request.EndpointUrl("feed.xml")` on a page links to its endpoint, and `SiteRequest.EndpointUrl(url, name)` to another
  page's (from `UrlOf`). `Request.AbsoluteUrl(path)` puts a path on the origin of the request's locale, for a feed or a calendar.
  Where the site has no origin configured, that is the request's own host in development; elsewhere the path stays a path, since a
  cache would keep whatever host a request named.
  Nothing adds `<link rel="alternate">` for a feed: a template adds it to `PageHead`.

### Words the site writes

The content's words come from the CMS; the words a template writes itself ("Read more", "Page not found", a menu's
`aria-label`) and how it writes numbers and dates are the site's code. A page renders in its locale's **culture**: the
request's `CurrentCulture` and `CurrentUICulture` are set for its template, layout and components, so `IStringLocalizer`
with `.resx` files (`Text.resx`, `Text.nb.resx`) speaks the page's locale and `@price` and `ToString("D")` are written its way.
It is the locale the path resolves to, also on the 404 and error pages and a page of the app's own, and in a locale whose
page is served from its fallback chain (the page is in the reading locale; the content may not be). A [page
endpoint](#page-endpoints)'s fragment or page renders in its page's culture; the handler itself runs in the host's, as a feed
writes for machines.

- `options.Culture` is a function of the `SiteRequest` that gives the culture: by default the one .NET knows by the locale's
  name (`RazorSiteOptions.CultureOf`: `nb`, `en-GB`), none for a name that isn't a culture's or under invariant globalization.
  Return another for such a name or to write `en` as `en-GB`, null to leave a page in the host's culture; `options.Culture =
  null` leaves every page there. `SiteRequest.Culture` is what was chosen.
- What machines read is written with `CultureInfo.InvariantCulture` all the same: `datetime` attributes, JSON-LD, URLs.
- `.resx` files are one way; the sample keeps a typed record per locale (`Text/Words.cs`), where a missing word is a build error.
  Aronia has no dictionary of its own.
- **Words editors change** (a call to action, the footer's text) are content: a localized [singleton](../../GLOSSARY.md) with a
  field per word, read like any other (`Site.SingletonAsync<T>()`, `cms.q.singleton(...)`). It gets drafts, changesets, approvals,
  preview, fallback and editing on the page, in every front end. Words that belong to the code stay in the code.
- **The headless front ends** set no culture: a site keeps its words by locale as
  the sample does (`samples/web/src/i18n.ts`), or uses its framework's i18n library.

### The page cache

```json
{ "Aronia": { "PageCache": { "Megabytes": 32 } } }
```

A site with no CDN in front of it can keep finished pages in the host's memory. It is off (`0`) until a size is set. Why it is built as it is:
[docs/plans/razor-page-cache.md](../plans/razor-page-cache.md).

- **What is kept:** the pages of entries that the site tells every shared cache it may keep, for as long as `s-maxage` (else `max-age`) of their `Cache-Control`
  says (a [cache limit](#cache-limits) shortens that) and at most an hour. So a page read with a visitor's groups, one the template or the app's middleware makes `private` or `no-store` or gives a cookie, a preview, and a host name that isn't the
  site's configured origin are rendered each time; so are redirects, 404s, 410s, page endpoints, `sitemap.xml` and the app's own pages. A page with a `nonce`, one that
  varies by a header other than `Host` and `Accept-Encoding` (and `Origin`, where the app's middleware says so), one that shows search results (the search index
  follows a publish later than its purge), one where a template caught a read that threw anything but a `badCursor` refusal, and requests of a user ASP.NET Core has signed in are too.
- **Before turning it on,** check that no template shows one visitor something of their own (a name or a basket from a cookie), the app's own data, or the time, unless it
  sets `Cache-Control: private` or `no-store`. A CDN needs the same.
- **One render at a time per page.** GETs that arrive while another GET renders the same page (same site, path, host and query) wait for it
  and are answered from the cache, so a publish doesn't make everyone who asks at once render the page. They are never handed that render's answer, only
  what the cache kept: a page that turns out not to be cacheable (`private`, a cookie, an error) is its own visitor's, and the others render their own.
  A page read before a publish isn't kept, so those waiting render it again, one for all of them. A request waits for at most two renders (the one it
  found and one that took it over) and two seconds in all, then renders alone. They go on without a render that fails, or that has run
  two seconds (a later request then takes its place); when its visitor leaves, the page isn't kept (it may lack what their leaving canceled) and one of them takes it over. A page whose last render couldn't be kept isn't
  waited for. A campaign link waits, and never renders for others; previews, visitors with groups, signed-in users, `HEAD` requests and other host
  names never wait.
- **Publishing** drops the pages that read what changed, on every host, usually within milliseconds: each host follows the event log. It is at most about two seconds where
  no signal comes. A host that can't read the log stops answering from its cache after a minute.
- **Bounds:** the page used longest ago goes first. A page over a quarter of the size isn't kept, and a path has at most eight variants by query, of which
  the page without one is never the one to go. Campaign parameters
  (`utm_*`, `gclid`, `fbclid`, `msclkid`, `mc_cid`, `mc_eid`) get the page without them.
- **Answers** are the same as rendered ones, with the headers the site gave the page (`Cache-Tag`, `ETag`, `Vary`, `Cache-Control` and a template's own) and what
  the app's middleware adds to each. `X-Aronia-Cache` says `hit`, or `miss` for a page
  that may be kept now. A bot's fetch is counted either way.
- **Each host has its own,** and it starts empty. A site-only host works alike, as it only reads. A schema plan makes every kept page a miss.

### Cache limits

A page that shows something no publish purges, such as a poll's numbers or stock, needs a shorter cache lifetime than the rest of the site. The code that renders the
changing thing says how long the page may be kept, in every front end:

| Front end | Call | Where |
|---|---|---|
| Razor | `CacheAtMost(TimeSpan.FromMinutes(5))` | a template or component view; `Request.CacheAtMost(…)` in a layout, another component or a page endpoint |
| TanStack Start | `cacheAtMost(300)` from `@aronia-cms/tanstack-start/server` | a server function, such as the loader's after `loadPage` |
| Astro | `Astro.locals.aronia.cacheAtMost(300)` | a page's frontmatter, a layout or a component |

The rules are the same everywhere, and `tests/fixtures/cache/cases.json` holds the C# and TypeScript copies of the header's rule together:

- **The shortest limit on the page wins,** whoever sets it and in any order. A limit only shortens the site's `CacheControl` (`cacheControl`), never lengthens it.
- **What it changes:** `s-maxage` and `max-age` are no longer than the limit (with neither, `s-maxage` is added), and `stale-while-revalidate` and `stale-if-error`
  are cut to what is left of the limit after them. With the default header, a limit of 300 sends `public, max-age=0, s-maxage=300, stale-while-revalidate=0`, so no
  shared cache that counts `Age` serves the page older than five minutes, and the first visitor after that waits for the render. A response with no `Cache-Control`
  gets none from a limit of a second or more.
- **`private` and `no-store` win,** so previews, signed-in visitors, restricted pages and errors are cached as before.
- **It holds for whatever the request answers:** a redirect or a 404 the page ends in too, and a not-found template can set one.
- **Values:** whole seconds (a fraction over is dropped). Zero, a negative number and anything under a second mean don't cache: the answer is `no-store` (`private,
  no-store` where it was private). So a computed limit such as `nextEvent - now` needs no check of its own. NaN and infinity are refused. A huge one is cut to what
  `Cache-Control` takes, and the site's header is the limit anyway.
- **Too late:** once the response's headers are sent (an Astro site with `stream: true`, a read that TanStack Start defers, Razor's `OnStarting`) no limit can change
  them. Development throws; elsewhere it is logged and the page is cached as its headers say.
- **The page caches** keep a limited page no longer than its limit, its `Cache-Control` or their own lifetime, and answer it with an `Age`, so a CDN in front counts
  the time it was kept here. `createTagCache` keeps a limited page with `max-age=0` alone for the limit, since that speaks to browsers. Pages without a limit are kept
  and answered as before, without an `Age`. A CDN-only header that the app sets itself (`CDN-Cache-Control`, `Surrogate-Control`) is the app's to keep in step.
- **A rewritten page** (`Astro.rewrite`): the answer has the shortest limit of both pages, and the time the inner page was already kept counts.
  A limit on the outer page doesn't shorten how long the inner page's own copy is kept.
- **A CDN** holds the limit if it counts `Age` (RFC 9111). One that ignores it can keep a page up to twice as long. A copy made before a page had a limit stays for the
  lifetime it was sent with, so purge the page when you first give it one.
- **Publishing still purges** by tag at once.
- **Tracing:** in development the answer carries `X-Aronia-Cache-Limit: 300; set by PollView`: the component, or the file that called (`by` names it in the
  JavaScript adapters).
- **Astro static builds:** a prerendered page is a file, so whatever serves it decides how long it is cached and only a new build changes it. The build warns for each
  such page: render it on demand (`export const prerender = false`), or build the site again that often. Astro's own route cache isn't used.

### Where it runs

- **In the host that serves the admin:** one process to run and deploy, what `dotnet new aronia --frontend razor` writes.
  The site and `/admin` may share a host name or have [one each](02-architecture.md#one-process-two-host-names-m19), which is recommended
  ([09](09-security.md#a-site-and-the-admin-on-one-host-name)).
- **In a host of its own** on the same database, with the same app and one setting: a [site-only host](02-architecture.md#site-only-hosts-m19).

On a shared host name the CMS's own addresses can't be pages ([03](03-content-model.md#reserved-addresses-m19)). With a host
name each, from one process, the CMS's addresses answer on the CMS's host name only, and the site's host name is all the
site's. Pages take images from `/__aronia` in every case, so they never need the CMS's host name (unless `Aronia:Media:BaseUrl`
names another host for files).

### Not included

Blazor's interactive modes, form and membership features, static export, and a .NET client over
HTTP.

## Members-only content

The front ends' part of visibility ([09](09-security.md#visibility-m20)):

- **The visitor's groups go with the read.** The front end signs visitors in itself and reads with its server-side read
  token, naming the visitor's groups per request: `createClient({ token, visitor: { groups } })` (or per call), which
  sends `Aronia-Visitor-Groups`. One token, carrying every group the site uses, serves every visitor; it never reaches
  the browser. Razor's `VisitorGroups` hook is the same thing in process.
- **`restricted` is a typed error.** `@aronia-cms/client` throws `RestrictedError` (with the `visibility` it needs) for a
  `restricted` problem, from REST and GraphQL alike. The TanStack Start and Astro adapters' catch-all routes render a
  "sign in to read this" page for it (the starters' own, to copy), with `401` or `403`; Razor challenges (above).
- **Astro static builds** skip restricted pages and list them in the build output, since a static page has no visitor.

*As built (M20-A)*: the visitor, the typed error, the adapters and Astro's static skip; restricted files since M20-C.

- `visitor: { groups }` is a signed-in visitor (`groups: []` for one in no group, sent as `signedIn`) and
  `visitor: null` one who isn't signed in (sent as `public`: public content only, though the token holds groups).
  Leaving it out of `createClient` reads with all the token's groups, which is right only for a script or a site without
  members-only content.
- **Every client an adapter hands out reads as a visitor who isn't signed in, unless the caller names the visitor**: in
  `withRequest`, `loadPage` and `clientForRequest` (TanStack Start's `visitor` option), in `Astro.locals.aronia.client` and
  `resolvePage` (Astro's hook), on a prerendered page and in the content loader (which have no visitor). So a page, a
  sitemap or a feed that is cached publicly was never read with the token's groups. Reading with them is something the
  caller asks for: `client.withVisitor(undefined)`. A preview's client reads its preview token's stack, every visibility
  included. The app's own `cms`, from `createClient`, is not an adapter's: what it reads for the public it reads through
  `cms.withVisitor(null)`. Each adapter's `visitor.test.ts` holds this for everything the adapter's modules export.
- A group is named as the read token holds it. The header lists names with commas, so a name `tokens.create` wouldn't take (empty,
  over 64 characters, with a space, `|`, `&`, `,`, a control character or anything outside ASCII, or `public` or `signedIn`) fails each read with a `TypeError` that
  says which; a page that reads nothing still answers. An app whose sign-in provider has groups of its own maps them to the
  token's: the model's where it declares groups ([04](04-schema.md#visibility-groups-m20)), else the free-form ASCII names it uses
  ([09](09-security.md#visibility-m20)).
- `cms.withVisitor(visitor)` makes a client for one; the header goes only with a token, given as `token` or as an
  `Authorization` header in `createClient`'s `headers` (one a custom `fetch` adds is unknown to the client). `RestrictedError` has
  `signedIn` and `visibility`; `isRestrictedError` tells it apart.
- TanStack Start: `loadPage(cms, path, { visitor })` reads for the visitor (a signed-in one's page is
  `private, max-age=0`; left out, the visitor `aroniaHandler`'s `visitor` hook named for the request, else `null`); a
  restricted page sets the response's status to 401 or 403 and `private, no-store`, and
  rethrows the `RestrictedError` for the route's error component to show. `aroniaHandler({ visitor: (request) => … })`
  is the hook: a signed-in visitor's request neither reads from nor fills the shared page cache.
- Astro: `aroniaMiddleware(cms, { visitor: (context) => … })` (a visitor who isn't signed in is `null` or `undefined`, as
  is every request without the hook, and every prerendered page);
  a signed-in visitor's requests skip the page cache and are `private`. `resolvePage` gives
  `{ kind: "restricted", error, response }` (401 or 403, `private, no-store`). The content loader reads as a visitor who
  isn't signed in and logs the members-only pages it left out.
- The starters don't have a "sign in to read this" page yet: how visitors sign in is the app's own, so they have
  nothing to link to. The adapters hand the error and status to the app's route.
- **Restricted images and files** come with signed URLs that expire within two hours; pages that show them are `private`
  already, so nothing caches the URL longer than the page. *As built (M20-C)*: the stub's `url` ends in `&access=…`, the
  same for every read in the hour; the image helpers (`imageUrl`, `imageSrcSet`, `<Image>`, Razor's `<Picture>`) append
  their parameters to it and so keep it. Nothing in a front end signs or needs to know ([09](09-security.md#visibility-m20)).

## Navigation

Pick the read by what the navigation is:

- **Curated menus** (header, footer, most sites' main navigation): the built-in `Menu`, a keyed singleton of nested
  `MenuItem`s ([04](04-schema.md)), read with `cms.q.singleton("menu", { key: "primary" })`, usually in the page
  shell's batch (Astro's `defineShell` and `readShell`, started beside `resolvePage`; a TanStack Start root loader runs
  beside the page's loader). Editors choose the items, their order and labels; it doesn't follow the tree, and its size is what
  they put in it.
- **The tree** for navigation that follows the pages. It is a paged depth-first walk ([06](06-api.md#trees)), so its
  cost follows what a page shows, never the size of the site:
  - *A menu that opens on click* (a section's side menu, a sub-menu, a file-tree view): read a page's children when
    it opens, `cms.q.tree({ root: id, depth: 1 })`. The first item is the page itself, then its children in order,
    each with `hasChildren`, which says whether to draw an arrow that opens it. A section of thousands of children
    pages by `next` (`cms.pages(...)`), so a long list can load as it scrolls.
  - *A whole structure* (a site's or section's whole menu, a mega-menu, a client-side tree, a static build's
    navigation): `cms.tree({ root, depth, maxNodes, pageSize })` walks every page of the walk and returns `{ root, truncated }`,
    `root` nested (each page with `children`, siblings in order). It stops at `maxNodes` pages (10 000 by default),
    and then `truncated` is true. The tree may change while it reads: when a page's `meta.treeVersion` differs from
    the first page's, it starts over once; if it changes again, it keeps what it read and drops pages it saw twice and
    pages whose parent it didn't see. A walk whose root stopped being live is a `not_found` error. Each page is up to
    500 pages of the tree in one request, a few milliseconds at the host, so even 100 000 pages are 201 requests
    (about 3 s); read a tree that size at build time or behind a cache rather than per request. `pageSize` (1 to 500) asks
    for fewer at a time, for a `select` that costs more than a request may at 500 (`usage`/`tooComplex`,
    [06](06-api.md#query-api)). `nestTree(items)`
    nests pages read by hand, such as from `cms.pages(cms.q.tree(...))`.
- **A huge section listed as content** (an archive of thousands of articles under one parent, sorted by date):
  `cms.entries(type, { where: { parent: id }, sort, limit })`, paged by `next` (`count: "exact"` gives the number of
  children); a listing sorts by fields, not by the pages' order in the tree.
- **Sitemaps and static builds**: the routes listing, a feed of every canonical route by locale and entry id, with
  `lastModified` and `alternates` ([06](06-api.md#as-built-m4-a-the-query-engine-and-the-rest-endpoints)). Each page
  costs the same at any site size, and it works in preview. It carries no tree: walk the tree for that.

```ts
import { robots, sitemap, type RouteItem } from "@aronia-cms/client";

// A sub-menu that opens on click: the page and its children, each with hasChildren.
const { items } = await cms.run(cms.q.tree({ root: sectionId, depth: 1, select: { heading: true } }));

// The whole site's navigation, nested (at most 10 000 pages unless maxNodes says otherwise).
const { root, truncated } = await cms.tree({ depth: 3 });

// Every route a visitor who isn't signed in may open, for a sitemap (an adapter's client reads as one already).
const visitor = cms.withVisitor(null);
const routes: RouteItem[] = [];
for await (const page of visitor.pages(visitor.q.routes({ locale: "en", limit: 500 }))) routes.push(...page.items);
// Absolute URLs on the site's origin in this environment (Aronia:Sites:main:Origin on the host): no domain in the code.
const site = await cms.site();
const xml = sitemap(routes, { site });
const txt = robots(site, { sitemap: "/sitemap.xml" }); // Disallow: / wherever the site isn't indexable (not production)
```

## Preview

```
admin/CLI/MCP ──preview.createToken (stack: changesets ± shared drafts)──▶ https://preview.example.com/__aronia/preview?path=/en/news/hello#token=arp_…
adapter page (tiny script) ──POSTs the token from the fragment──▶ adapter route ──validate──▶ CMS (who, which changesets, expiry)
front end ──sets HttpOnly, Secure, SameSite=None, Partitioned cookie──▶ redirect to /en/news/hello
SSR requests ──with preview token──▶ Query API (overlay; private, no-store)
@aronia-cms/preview bridge ◀──SSE via adapter proxy── changes in the changeset → framework refresh
```

- The token travels in the URL **fragment**, which browsers never send to servers, so it doesn't end up in server,
  proxy or CDN logs. A tiny bootstrap page posts it to the adapter route, which swaps it for an HttpOnly cookie
  straight away. It never sits in client-readable storage. The redirect target must be a same-origin relative
  path without dot segments, so it stays one whatever is done to it afterwards. Preview links use the site's `preview` host when one is configured. The cookie is partitioned (CHIPS) so the preview also works inside the admin's iframe.
- **Live preview through server re-rendering.** When a draft changes, the bridge receives an SSE event and asks the
  framework to refresh. The server re-renders with the new draft data, so it works the same with server components,
  islands and plain SSR, and no client-side data patching is needed. Since M17-B the admin's pane also
  patches plain text in place as an editor types ([Editing on the page](#editing-on-the-page)), before the server's
  render catches up.
- `/__aronia/preview/exit` leaves preview. A visible preview badge shows the stack (shared drafts, changesets) and
  the expiry. In the admin's frame (the editor's pane, the full-screen preview) the badge is left out: the admin shows
  the layer and its own way out.
- Preview links can be handed out by agents. A link from MCP is signed and short-lived, audited, and limited to the
  changesets the actor may read.
- As built (M4-B): the Query API side. A preview token works on every Query endpoint of its site (resolve, listings,
  trees, routes, batch, search), with `private, no-store` responses that still carry cache tags; the adapter route,
  the cookie swap, `/__aronia/preview/exit`, the badge and the SSE bridge came with M6 (below). `@aronia-cms/client` already takes
  a per-request `token`, so a preview read is `client.run(q, { token })`.
- As built (M6-A), the handshake's server side: `preview.createToken` (`aronia cs preview`, the `preview_link` MCP
  tool) makes the token and the link: the host puts the token in the site's preview address (`url`, from
  `Aronia:Sites:{site}:PreviewUrl` or the site's origin, [03](03-content-model.md#sites)). The adapter's route validates the token it was
  posted with `GET /api/query/v1/preview` (`Authorization: Bearer arp_…`): `{ kind: "preview", site, changesets,
  shared, cursor, expiresAt }` on success, `unauthenticated` (`invalidToken`, `tokenExpired`, `tokenRevoked`) otherwise. It
  then sets the cookie to expire at `expiresAt` (never later) and redirects to the same-origin relative path. SSR reads
  send the cookie's token as the bearer token.
- As built (M6-B), `@aronia-cms/preview` (framework-free, Request in and Response out) with `handlePreviewRequest(request,
  { baseUrl })` for the adapter routes under `/__aronia/preview`:
  - `GET /__aronia/preview?path=…` is the bootstrap page: a script (allowed by a `script-src 'sha256-…'` CSP) reads
    `#token=arp_…`, removes it from the address bar and posts it with the path as a form;
  - `POST /__aronia/preview` checks the token with the CMS, sets `aronia_preview` (`HttpOnly; Secure; SameSite=None;
    Partitioned; Path=/; Expires=` the token's expiry) and answers 303 to the path (`safeRedirectPath`: one leading
    `/`, no scheme, host, backslash, control character or dot segment (`.`, `..`, `%2e` included); anything else goes to `/`); an invalid token is 401 and sets
    nothing;
  - `GET /__aronia/preview/exit?path=…` clears the cookie and redirects; a browser that says the request comes from another site
    (`Sec-Fetch-Site: cross-site`) gets a 403, since only the site's own badge links there (`Aronia.Razor`'s does the same);
  - `GET /__aronia/preview/stream` proxies the host's `GET /api/query/v1/preview/stream` (server-sent events: `ready`,
    `change` with the event log position whenever shared drafts, publishing or one of the stack's changesets record an
    event, `expired`) with the cookie's token, since EventSource can't send the HttpOnly token itself;
  - every response is `private, no-store`. `previewSessionOf(cookieHeader, { baseUrl })` gives SSR the token and
    session (null when the token stopped working, so the page falls back to published content).

  In the browser, `startPreviewBridge({ refresh })` listens to the stream and calls the framework's refresh once per
  burst of changes (and reloads when the token expires); `mountPreviewOverlay({ session })` shows the badge (the stack,
  "shared drafts + 1 changeset", the expiry, and an Exit link) and outlines editable regions. `@aronia-cms/react`'s
  `PreviewBridge` mounts both in preview.

### A change the stream missed

The stream sends what happens after it opened. A draft saved after the page's content was read and before that (an autosave
while the page reloads) would send nothing, and the page would show the old content until the next change. So the page says
which events it was rendered with, and the stream says whether there have been others:

- **The page's cursor** is `cursor` in the preview session: which events of the token's stack (shared drafts, publishing and
  its changesets) there were, read with the token's check, *before* the page's content. `GET /api/query/v1/preview` answers it,
  `checkPreviewToken` and `previewSessionOf` pass it on, and `Aronia.Razor` reads it in process. The loaders of a page that
  TanStack Start renders on the server share one check per request, so it is older than what any of them read.
- **The rule** (`startPreviewBridge({ cursor, refresh })`): the bridge opens the stream with `?since=` the page's cursor, and
  when `ready` says `changed`, the page refreshes once, as after a `change`. Each event's `id` is the cursor the stream is at,
  so a page updated in place moves along with it. When the stream drops, the browser's reconnect names the last one
  (`Last-Event-ID`, which goes before `since`); a stream the bridge opens again itself is new to the browser, so its `?since=`
  names it. Either way `ready` answers for the time in between. The adapters' proxies pass both on.
- **A cursor isn't a position.** Positions are given out when an event is written, not when it commits, so on Postgres a write
  can commit after another one with a higher position, and comparing positions would never show it. The cursor is the read's
  snapshot: where transaction ids had come to, and those still running. A change is an event of a transaction that snapshot
  couldn't see, whatever its position. So `change` is sent as soon as each write commits, and unlike the event log's consumers
  ([ADR 0022](../adr/0022-event-consumers-read-in-transaction-order.md)) the preview never waits for another transaction. On
  SQLite, with one writer, it is the newest position.
- **After a dump is restored on another server**, its events keep the transaction ids of the server they were written on, usually far
  ahead of the new one's. They aren't changes, and a CMS host numbers them again when it starts ([ADR 0022](../adr/0022-event-consumers-read-in-transaction-order.md#another-servers-ids-413)).
  A cursor from the old server, ahead of the new one's ids, answers `changed`: a page that was open during the move refreshes once.
- **A cursor is at most 1000 characters**, as it goes in a URL and lists the transactions running at the read (room for some
  hundreds). Where that is too few, it lists the oldest, and everything from the first that doesn't fit counts as unseen: a change may
  refresh the page once more than needed, and none is missed. The running stream compares with the whole snapshot. The stream
  refuses a longer cursor, or one its storage can't read, with `badCursor` (400, which the proxies pass on).
- **No loops.** A frame remembers which page it last refreshed and the stream's cursor then (`sessionStorage`, per slot). A page
  that comes back from the reload as it was (from a cache, say) asks for changes since the remembered one, so it isn't reloaded
  for the same change again; a frame that can't store it names no cursor, and neither does one that comes back at the very cursor
  it was refreshed for (a bounded one, above). A change to an entry the page doesn't show is one
  refresh, as it is from `change`, and a series of autosaves at most one for each.
- **Older versions.** Without a cursor on the page (an older host) the page is taken to be current when the stream starts, as
  before; an older `@aronia-cms/preview` ignores the field.

### A stream that ended

A browser opens a dropped stream again by itself (after the host's `retry`, 3 s), but gives up for good on an answer that isn't
an event stream: the 502 the adapter's proxy, or one in front of a Razor site, gives while the CMS restarts. The bridge then
asks the stream's address once with `fetch`, since `EventSource` doesn't say why it ended, and goes by the status:

- **The token stopped working** (401): as with `expired`, the page reloads and shows published content. A page whose stream
  never started does nothing, so it can't reload over and over.
- **There is no stream there** (another answer below 500, except 408 and 429, on a page whose stream never started): the bridge
  stops. Once a stream has started, such an answer comes from a proxy that has lost the site for now.
- **The host can't read the cursor** (400 to a stream that named one; the content was moved to another storage, say): the next
  stream names none, and the page refreshes once when it starts.
- **Anything else** (no answer, 5xx, 429 as `tooManyStreams`): the bridge opens a new stream after 2 s, then 4, 8, 16 and every
  30 s, for as long as the page is open; a `ready` starts the waits over. What was saved meanwhile shows by the rule above.

The CMS may also go just as the page is about to show a change the stream had already sent:

- A refresh that comes due while the stream is away waits for the next `ready`: the CMS is likely away too, and the page would
  become an error page.
- A refresh may have started just before, and a framework's refresh doesn't say whether it got its answers. So when one for a
  change started less than 10 s before the stream ended, the page refreshes once more at the next `ready`. That refresh doesn't
  count for this rule, so a stream that keeps ending causes no more.
- In TanStack Start a loader that fails puts the route's error page in the place of the page, its bridge included. `AroniaPreview`
  then runs the loaders again after 2 s, then 4, 8, 16 and every 30 s, until they succeed or the person goes to another page.
- A page that reloads (Razor, Astro) and loses its CMS in the middle of that shows the browser's or the site's error page, which
  has no bridge: it is loaded again by hand.

### The admin preview pane

*As built (M13-B)*: the admin ([13](13-admin.md#preview)) shows the site in an iframe, so the handshake carries the
admin's origin and the site must let the admin frame it.

- **The admin's origin.** The admin's link adds `admin=<origin>` to the fragment
  (`#token=arp_…&admin=https%3A%2F%2Fcms.example.com`). The bootstrap page posts it with the token. `GET
  /api/query/v1/preview` answers `adminOrigin` too: the admin origin this host vouches for (`Aronia:Admin:Origin`,
  else its issuer's origin; null without the admin). The adapter sets `aronia_preview_admin` (the same attributes and
  expiry as `aronia_preview`) only when the posted origin equals the host's, and clears it otherwise;
  `previewSessionOf` gives `session.adminOrigin` only while the cookie still equals the host's answer. A link that
  names another origin previews as before, without the focus and highlight links. The overlay never uses
  `document.referrer` (the admin's frame sends none).
- **The protocol** is version 1 (version 2 since M17-B, [Editing on the page](#editing-on-the-page)), and every message
  carries `version`; a message with another version is ignored.
  From the site to the admin: `{ type: "aronia:ready", version, path }` (since M17-B with `features`) when the overlay
  mounts (the page shown, which the admin keeps across a token renewal) and `{ type: "aronia:focus", version, entry, locale, path }` when a region is
  clicked, both posted with the admin origin as the target. From the admin: `{ type: "aronia:highlight", version,
  entry, path? }`, accepted only with the admin origin from the parent window: it outlines the entry's regions at
  that path or inside it (no path: the whole entry; none there: the closest region it sits inside), scrolls the first
  into view, and stays applied as the page re-renders; `entry: null` clears it. Since M17-B the admin also posts
  `aronia:patch` as a plain text field changes ([Editing on the page](#editing-on-the-page)), accepted as a highlight
  is. The admin posts only to the preview URL's origin and accepts only from its frame's window and that origin.
- **Framing.** The admin's CSP has `frame-src <the preview URL's origin>` (and still `frame-ancestors 'none'`). The
  site's pages say `frame-ancestors 'self'`, and in a preview whose admin origin the host confirmed that origin too, so the pane frames them and no other site
  does ([09](09-security.md#a-sites-pages)). A site that sends framing headers of its own must let the admin's origin in: no `X-Frame-Options:
  DENY`/`SAMEORIGIN` on preview pages, and the origin in its `frame-ancestors`. The cookies are `SameSite=None; Secure; Partitioned`, so the preview works
  in the frame when the admin and the site are on different sites. Once a preview's token has
  stopped working its page is a visitor's again, which an admin on another origin can't frame: the pane renews its token before that.
- **React.** `PreviewBridge` keeps its stream and overlay across server refreshes (it mounts again only when the
  session changes in more than its cursor), so no `change` event is lost between renders.

*As built (M14-A)*: the carry-overs from M13-B's verification.

- **A token per frame (slots).** One browser can preview two layers at once (two admin tabs, one on the shared drafts
  and one in a changeset), and cookies are per site, not per frame. So the admin names a **slot** per tab (12 random
  letters and digits, kept in the admin tab's `sessionStorage`, `aronia:admin:previewSlot`, so a reload of the admin
  reuses it; M14-A2; Duplicate tab and `window.open` copy it, so a tab claims it on load on a `BroadcastChannel`,
  `aronia:admin:preview-slots`: it asks who has it, every tab answers for its own, and one that hears its slot is taken
  picks and keeps another; M14-A3) and adds `slot=<slot>` to the link's fragment. The bootstrap page posts it with the token, and
  keeps `{ slot, secure, locale }` in the frame's `sessionStorage` (`aronia:preview`). The adapter then sets the slot's own
  cookies, `aronia_preview_s_<slot>` (the token) and `aronia_preview_admin_s_<slot>` (the admin origin), both `HttpOnly`
  with the attributes and expiry above, and a script-readable selector, `aronia_preview_slot=<slot>` (`Path=/`, and
  `Secure; SameSite=None; Partitioned`, or `SameSite=Lax` where the cookie isn't secure), and redirects to the page with
  `aronia_slot=<slot>` in its query. Entering a slot expires the cookies of the oldest other slots beyond sixteen
  (`MAX_PREVIEW_SLOTS`, `PreviewRules.MaxSlots`; browsers send a path's cookies oldest first), so admin tabs opened and closed over
  a day don't pile cookies up. Sixteen because an admin tab uses up to three slots at once (the pane's, and the compare route's
  or the changeset page's pictures' two, M24), so five tabs comparing at once keep theirs, and because each slot costs the
  `Cookie` header about 140 bytes (its token and admin-origin cookies, with a 13-character slot, a 36-character token and an
  origin like `https://cms.example.com`): sixteen are about 2.2 KB, and about 4 KB at the longest slots and a 100-character
  origin, well under the 8 KB that proxies commonly allow a request's headers, with room for the site's own cookies (the
  preview package's test measures both).
  - **Every request names its slot** (M14-A2), so no cookie both frames write decides what a request reads: the
    frame's overlay and bridge install a transport (`installSlotTransport`) that adds a `aronia-preview-slot` header to
    the frame's same-origin `fetch`es (a client-side router's loaders and server functions, and so every refresh), and
    sends a same-origin link or form that nothing else handled (a full-page navigation: the page's own handlers, a
    router's included, run first) to its URL with `aronia_slot`; reloads (`reloadPreview`, the Astro bridge's refresh
    and an expired token's) keep it in the URL; the stream's URL carries `?slot=`. The server half reads the slot a
    request names (`requestedPreviewSlot`: the header, then the query parameter, then that parameter on a same-origin
    `Referer`) before the selector (`previewSessionOfRequest`, `previewTokenOfRequest`, or `previewSessionOf(cookies,
    { slot })`); the adapters do. The admin and the exit link never see the parameter (`withoutSlotParam`).
  - **A locale beside the slot** (a site with a host per locale): the pane frames one origin, the preview route's, so
    its paths can't say the locale. The pane's link carries `&locale=` beside `path` (the form's locale), the bootstrap
    posts it and keeps it in `aronia:preview`, the adapter's redirect adds `aronia_locale=<locale>`, and the transport
    names it as it names the slot (an `aronia-preview-locale` header on fetches, `aronia_locale` on full-page loads).
    The adapters read it (`requestedPreviewLocale`) only in preview, where a valid named locale wins over the host (the
    preview route may be one locale's own origin, and the form may be in another); a redirect to another locale stays on the pane's origin with that locale named. The pane's resolver, which
    follows the frame's navigations, resolves in the form's locale. `withoutSlotParam` drops `aronia_locale` too.
  - The selector cookie is only the fallback for a load nothing could name: a redirect's target, or a history entry a
    client-side router made, revisited by a full-page load. It is read only for a load into a frame (`Sec-Fetch-Dest:
    iframe`, or a browser that sends no `Sec-Fetch-Dest`; `readsPreviewSelector`): the admin and the site usually share
    a site (ports and subdomains don't partition cookies), so the site opened in a tab of its own sends the frames'
    cookies too, and must show what is published. Such a tab is in preview only through a slot it names itself, with
    the badge and Exit: the bootstrap gives a link without a slot (Open in a new tab, a shared link, the MCP server's
    preview link) a random one, so that preview is the tab's only and the site in any other tab stays published. The overlay points it at its frame's slot when it mounts,
    on every pointer down and key down, on focus and on `pageshow`.
  - Exit with a slot (`/__aronia/preview/exit?slot=…`) clears only that slot's cookies, so leaving one frame's preview,
    or a tab opened with Open in a new tab, leaves the others alone. The plain cookies are only for a client that posts
    no slot (not the bootstrap); entering one clears the selector. The tokens stay `HttpOnly`; the
    selector and the parameter name a slot and hold no secret.
- **`aronia:ready` after client-side navigation.** The overlay posts `aronia:ready` again whenever the page's path
  changes without a load: through the Navigation API's `currententrychange` where the browser has it, else by wrapping
  `history.pushState` and `replaceState` and listening to `popstate`, once per new path (the pane keeps the page for a
  token renewal and for showing the pane again).
- **The frame** is sandboxed: `allow-scripts allow-same-origin allow-forms allow-popups
  allow-popups-to-escape-sandbox` (forms for the bootstrap's post, popups for the site's own new-tab links). The admin
  acts on `aronia:focus` only while the frame's message follows a person's click or key press there
  (`navigator.userActivation.isActive`, which a frame's activation sets for the page that frames it), so a script in the
  previewed site can't move the form's focus by itself.
- **Origins** are compared as a browser does: scheme, host in ASCII (punycode) and port when it isn't the scheme's
  default, without user info. The host builds `frame-src` and `adminOrigin` that way from every site's preview address
  (`Aronia:Sites:{site}:PreviewUrl`, else its origin) and `Aronia:Admin:Origin`.
- **Across sites.** `e2e-admin.sh` runs the preview a second time with the site on `http://127.0.0.1` framed by the
  admin on `http://localhost` (two sites): the page, an unpublished image and an edit all show, through the partitioned
  cookies. Chromium treats both as secure contexts; on plain http under another host name, `Secure` cookies don't
  work, so a real deployment previews over https.

## Visual editing

- `editable(entry, "heading")` or `editable(section, "headline")` returns `data-aronia` attributes
  (`entryId:locale:path`, with component paths keyed by **component key**: `sections[k:7Hq2].headline`). The field
  argument is typed as a `FieldPath<T>` of the entry or component passed in, so a typo is a compile error. Index paths
  (`blocks[0]`) break when items are reordered.
- Attributes render only in preview. Outside preview `editable()` returns nothing, so it costs nothing.
- The bridge outlines editable regions. Clicking one posts `{ type: "aronia:focus", entry, locale, path }` to the
  parent window, and the admin replies with `aronia:highlight`. *v2 (M13)*: every message carries a protocol `version`,
  and the overlay takes the admin's origin from the preview handshake instead of the referrer ([13](13-admin.md#preview);
  as built in [The admin preview pane](#the-admin-preview-pane)).
  Before the admin exists, the overlay offers "copy
  ref", so a developer or agent can run `aronia get <ref> --path <path>`.
- *M17*: stega marks find regions without attributes, and plain text is edited on the page in the admin's pane
  ([Stega](#stega), [Editing on the page](#editing-on-the-page)).
- As built (M6-B): `editableAttributes(entry, path, active)` and `editableComponentAttributes(entry, field, component,
  path, active)` in `@aronia-cms/preview`, with `FieldPath<T>` typing the path by the entry or component passed in. Whether
  a page is in preview comes from the request, not the entry, so React reads it from context: `const editable =
  useEditable()`, then `editable(entry, "heading")` and `editable.component(entry, "sections", section, "headline")`
  (component paths need the entry and field the component sits in: a list's component is addressed by its key,
  `sections[k:7Hq2].headline`, a field's only component without one, `factBox.title`). A shared component's fields are its own entry's:
  `editable.component` addresses them there, from its root (`{sys.ref}:{sys.locale}:headline`, the entry's locale when the
  read doesn't carry one), so the admin opens the shared entry. A component's view gets an `edit` that knows all this
  ([Component views](#component-views)). `entryScope` and `componentScope` are the rule for code that builds an address
  itself; the engine's marks, Razor's `ViewOf.ScopeOf` and these run the same fixture (`tests/fixtures/addresses`). Clicking a region in the admin's iframe posts
  `aronia:focus` to the admin origin the handshake confirmed (since M13-B; before, the referrer's); standing alone, or
  framed without a confirmed origin, Alt-click copies `aronia get <id> --locale <l> --path <p>` (only when the address holds
  an entry's id, a locale and a field's path as the CMS writes them, since the command is pasted into a terminal; regions outline on hover only
  in the admin's pane, or there while Alt is held, so a preview tab of its own looks like the site); the overlay's
  styles sit in a cascade layer (`@layer aronia`), so any rule of the site's wins (but for the colour of the
  badge's link, which a site's `a { color }` would make unreadable), and take the regions' look from custom properties
  a site sets (`--aronia-region-color`, `--aronia-region-width`, `--aronia-region-style`,
  `--aronia-region-offset`, `--aronia-region-fade-in`, `--aronia-region-fade-out`, `--aronia-region-delay`,
  `--aronia-region-group-strength`, `--aronia-highlight-fill`); hover outlines only the innermost region under the
  pointer, after a short delay and fading in and out (not under reduced motion, and not on load), a region holding
  others (a list, an item) fainter, and keyboard focus outlines a region the same way; `aronia:highlight`
  from the admin outlines the matching regions. The sample front end marks its pages' headings, summaries, intros and
  bodies, its sections', fact box's and pull quotes' fields and the listed articles' headings (each its own entry); both
  starters (TanStack Start and Astro) mark their pages' headings and summaries, and the Astro adapter's overlay reads
  the session's `adminOrigin` as React's does.

### Component views

A component field is rendered by a view per component type, and the list picks it and tells it where its fields are edited,
as Razor's `ComponentList` and `ComponentItem` do ([Templates and component views](#templates-and-component-views)):

```tsx
<ComponentList items={entry.fields.sections} of={entry} field="sections" components={{ hero: Hero, quote: Quote }} />
<ComponentItem value={entry.fields.factBox} of={entry} field="factBox" components={{ factBox: FactBox }} />
<RichText value={entry.fields.body} of={entry} field="body" components={{ quote: Quote }} />

function Hero({ fields, edit }: ComponentViewProps<HeroComponent>) {
  return (
    <section {...edit("image")}>
      <h2 {...edit("headline")}>{fields.headline}</h2>
      <ComponentList items={fields.buttons} of={edit} field="buttons" components={{ button: Button }} />
    </section>
  );
}
```

The same in React and Astro (`@aronia-cms/astro/ComponentList.astro` and `ComponentItem.astro`, views typed with `type Props =
ComponentViewProps<Hero>`):

- A view gets `fields`, `componentKey` (the component's key; React keeps `key` for itself) and `edit`. One in rich text gets
  `node` too, so a view that doesn't use it works in both places.
- `edit("headline")` gives the attributes to spread: `data-aronia` in preview, nothing outside it. It knows whether the component
  is in a list, alone in its field, in rich text or shared, so a view never builds an address. Its paths are typed, with the
  fields of plain objects (`edit("source.name")`). Text finds its field through its [stega mark](#stega) without it; an image, a
  reference, a boolean or an empty field doesn't.
- `of` is what the field is in: the entry, or in a view its `edit`, for components in components. `field` is typed as one of its
  fields that holds components. `RichText` takes both, optionally: without them its embedded components are only shown.
- `components` has a view for every type the field allows: a missing one is a type error. (`RichText.astro` can't type its
  map; use `satisfies RichTextComponents<C>` there.) A shared registry for every component type is
  `ComponentViews<AnyComponent>`; `Exclude<AnyComponent, { type: "menuItem" }>` leaves the built-in menu item out. When
  content has a type the site doesn't know yet, the page leaves it out and logs a warning, once per type, and never
  fails. `null` leaves a type out on purpose, as Razor's `[assembly: WithoutView]` does.
- `ComponentList` and `ComponentItem` take `props`: an object, or a function of the item, spread on each view after its
  own `fields`, `componentKey` and `edit`. Those three (and React's `key`) may not be keys of `props` (a type error), and
  `P` may be any object type, including a named interface. A view declares the extra props it needs on its props type
  (`ComponentViewProps<Hero> & { tone: string }`), and `ComponentViews<C, P>` carries `P`; the list infers it from
  `props` (not from `components`) and checks the views against it. React's `ComponentList` also takes
  `children(view, item)` to wrap each rendered view (an `<li>`, say); a component without a view is left out (so is a shared one
  that came without its `fields`, past what an entry's read expands, [06](06-api.md#paging-selection-filtering)), not
  wrapped. Astro has no wrapper pattern, so `@aronia-cms/astro` exports `viewOf(components, component, of, field, key,
  active, extra?)`, returning the view and its props (`fields`, `componentKey`, `edit`, then `extra`), for an app that
  writes the loop itself.
- `edit` is a prop in both because Astro has no context. It is a function, so an Astro component that hydrates (`client:load`)
  can't take it: give it what `edit("image")` returns.

A view can also ask which page it is on, without a prop from its template:

- In React, `usePage<Schema>()` returns the page (`entry`, `route`, `breadcrumbs`) or null outside `PageTemplate`. `PageTemplate`
  provides it through a `PageContext`, and `PageProvider` provides one for an app that renders its templates itself; both are
  re-exported by `@aronia-cms/tanstack-start`. It is a hook like `usePreview`, so an island that hydrates in the browser is
  passed what it needs as props.
- In Astro, `pageOf(Astro.locals)` returns the page or null (on a 404, or a page rendered without the middleware).
  `resolvePage` sets `Astro.locals.aronia.page` when it resolves a page, and `PageTemplate.astro` sets it from its `page` prop
  on a prerendered page rendered from the content store. `AroniaLocals<Schema>` types the page by the schema's page types.

The value is whole, as Razor's `SiteComponent.Page` is. In preview the entry's text carries stega marks like any other:
`id`, `type` and `locale` are safe to compare, and text needs `stegaClean`.

`componentEdit` and `viewFor` in `@aronia-cms/preview` are what both adapters' lists are made of. `editable.component` stays, for a
page that renders a component itself.

### Stega

*M17-A*: inside the admin's preview pane, the preview responses carry each field's address hidden in its
strings, so a click maps to its field without `editable()`. The address is the one `editable()` emits
(`entryId:locale:path`, components and object items by key), so stega is another way the overlay finds a region, not
another protocol. It is on by default and only ever in the pane: published reads, a preview tab of its own and a
frame without a confirmed admin origin never carry it.

- **Asking for it.** A Query API read with a preview token and the header `Aronia-Stega: 1` gets its values marked;
  the response says `Aronia-Stega: on` (and `Vary: Aronia-Stega`). Without a preview token, or with the host's
  `Aronia:Preview:Stega` set to `false`, the header is ignored and the response says nothing. Marking is done in the
  query engine as it projects values ([06](06-api.md#stega-marks)), so REST, `batch` and GraphQL mark the same values,
  and an expanded reference carries its own entry's addresses. The adapters send the header while the session has a
  confirmed admin origin (`session.adminOrigin`, [The admin preview pane](#the-admin-preview-pane)); an adapter's
  `stega: false` option stops them, for a front end that can't take marked strings.
- **What is marked.** Only text a person reads:
  - `text` fields with no `[Format]`, and items of a list of such text;
  - rich text: the first text node of each top-level block carries the field's address (a component inside it, the
    component's fields by its key where the address can name them); a code block carries none (code is copied and
    run, M17-B);
  - the same inside components and objects, by key;
  - a shared component's fields, in a component field or in rich text, with its own entry's address: `{id}:{locale}:{path}`
    with the path from that entry's root and the locale of its document as read (`sys.locale`: the reading locale, or one
    from its reading chain), so the admin opens the shared entry. Its fields follow the same rules as any entry's.

  Never: slugs, links, enums, numbers, dates and times, references' ids, keys, assets and their blobs, `[Unique]` text
  (it is an identifier), `[Hidden]` fields, `sys`, route paths and anything the engine computes for addressing. A model
  turns marking off for one field with `[Stega(false)]` ([04](04-schema.md#editor-and-query-metadata)).
- **The mark** is appended to the value (a rich-text block's is put before its first text, since M17-C: the overlay
  makes the block the region of a mark that opens a text, and only the element holding a plain value's): `U+2064`, the UTF-8 bytes of the address written as four characters each
  (two bits per character, high bits first: `U+200B` 0, `U+200C` 1, `U+200D` 2, `U+2060` 3), then `U+2064`. Every one
  of them is default-ignorable (invisible, zero width, silent in screen readers), none is whitespace to `trim()`, and
  a value already carrying a mark isn't marked again. An empty value isn't marked. A mark that doesn't decode to an
  address is ignored by everything that reads marks.
- **The codec** is written twice, on purpose: the engine's encoder (`Aronia.Content.Stega`) and `@aronia-cms/preview`'s
  `stega.ts` (`stegaEncode`, `stegaDecode`, `stegaClean`, `stegaSplit`), re-exported by `@aronia-cms/react` and
  `@aronia-cms/astro`. Both suites run `tests/fixtures/stega/cases.json` (and the client's copy of the clean rule,
  `withoutMarks`, its decode cases). `stegaClean(value)` removes every mark from a
  string and passes anything else through; `stegaClean(object)` cleans a value deeply.
- **What a front end must not do with a marked string**: compare it (`title === "Home"`), use it as a key or a lookup,
  cut it to a length, or put it in a URL. Clean it first. The adapters' helpers clean what they write outside the
  body (`pageHead`, `seoHead`, `<title>`, meta tags, JSON-LD, `alt` written by `Image`), and the client cleans values
  it uses itself (paths it resolves, cache keys). The sample front end and both starters clean where they compare.
- **Marks in text only.** Where a front end sends a page whole, the page keeps its marks only in its text and in the
  attributes the overlay reads (`alt`, `title`, `aria-label`); the head, every other attribute, comments, scripts,
  styles, titles and text areas lose theirs as the page is sent, so a template that writes a marked value into a class
  name, a URL or the head itself breaks nothing in the pane. Razor's pages (`Markup.WithMarksInTextOnly`) and Astro's
  middleware (a page read whole, without `stream`; `astro-island` elements, which hydrate from their props, are left as
  rendered) do this. The TanStack Start adapter doesn't: it streams the page and puts its loaders' data in a script for
  hydration, which a pass over the HTML would set apart from what the client renders; there the helpers clean what they
  write, and a template cleans a value it puts in an attribute or the head itself (`stegaClean`). The walk is written
  twice, on purpose (`Aronia.Razor`'s `Markup` and `@aronia-cms/preview`'s `withMarksInTextOnly`), on one set of
  fixtures (`tests/fixtures/stega/markup.json`).
- **The overlay** finds marks in text nodes (a `TreeWalker` at mount, then a `MutationObserver`) and in the `alt`,
  `title` and `aria-label` attributes, and keeps each element's addresses in a `WeakMap`: it never writes to the DOM
  the framework renders, so hydration is untouched. A marked text node's region is its parent element; an element
  with several marks (a byline, "By {author} on {date}") is one region per mark, the one under the pointer chosen by
  the text's own box (`Range.getClientRects`). A `data-aronia` attribute wins over marks for its element and what it
  holds. Regions found from marks outline, focus, highlight and Alt-click copy as attributed ones do. Copying text out
  of the frame (`copy`) puts it on the clipboard without marks.
- **Cost.** A mark is four characters per byte of address (about 250 for a typical one) and only in the pane's reads,
  which are `private, no-store` already. `stegaClean` is linear; the overlay's scan is bounded by the text nodes the
  page has and runs again only for nodes a mutation added or changed.

*As built (M17-A)*:

- **The codec.** `stegaEncode(value, address)` appends the mark (an empty value, or one holding any `U+2064`, comes
  back as it is); `stegaDecode(value)` is the first mark's address that is one (`parseEditableRef`'s rule: an entry, a
  locale and a non-empty path), else null; `stegaSplit(value)` gives the pieces `{ text, address, start, end }` (the
  text up to each mark, marks removed, with its UTF-16 span in the marked string; text after the last mark is a piece
  with a null address); `stegaClean` removes every `U+2064` with the run of mark characters after it and a closing
  `U+2064`, so a mark that doesn't decode, or one cut short by a `slice`, goes too, while a zero-width joiner in an
  emoji stays. Nothing that is left holds a `U+2064`, so no mark is either, also where one was inside another. A mark that doesn't decode is junk: removed by all three, never an address. The C# side is
  `Aronia.Content.Stega` (`Mark`, `Encode`, `Decode`, `Split`, `Clean`); both suites run the fixtures
  (`StegaFixtureTests`, `stega.test.ts`).
- **The engine.** `ReadScope.Stega` (only ever true for a preview stack) is set from the header and
  `Aronia:Preview:Stega` (`PreviewOptions`) where the endpoints resolve the scope; `DocumentShaper` marks each entry
  after selection and before deprecated aliases are copied (`StegaMarker`), so an expanded reference is marked with its
  own entry's addresses as it is shaped, a GraphQL field reads the marked value, and the cache tags, filters and sorts
  never see a mark. Besides the list above, an asset's own fields (an image's `alt`), a keyed singleton's key and
  computed values aren't marked; a shared component's fields carry their own entry's address (`StegaMarker` reads it
  from the component's `sys.ref` and `sys.locale`; Razor's `ComponentList`, `ComponentItem` and `RichTextView` give its
  view the same scope, and `editableComponentAttributes` the same address); a list of text marks each item
  with the list's path (`tags`), as its items have no keys.
- **The adapters.** `previewWantsStega(session, enabled)` (`@aronia-cms/preview`) decides; the TanStack Start adapter
  (`withRequest`'s `stega` option, so `loadPage` too) and Astro's middleware (`stega`) bind the client with
  `withStega(true)`, which sends `Aronia-Stega: 1` with a token only. `pageHead`, `seoHead` (both adapters) and both
  `Image` components clean what they return, as `jsonLd` does with [structured data](#structured-data); the client
  removes marks from paths and URLs it resolves. The sample front end cleans the body before cutting the description to a
  length; the starters compare nothing, and their templates say where to clean.
- **The overlay.** `MarkIndex` (`packages/preview/src/marks.ts`) keeps the regions in a `WeakMap` by element (and a
  set of the elements, pruned of those that left the page, for highlighting). The outlines of regions found from marks
  (hover, and the admin's highlight) are boxes in a layer of the overlay's own (`#aronia-regions`, in page
  coordinates, placed again on scroll and resize), with the same custom properties as attributed regions; the pointer
  cursor comes from an attribute on `<html>`, as the overlay's other state does. The overlay's own nodes carry
  `data-aronia-ui` and are never read for marks. A copy puts the selection on the clipboard as cleaned text and HTML.

*As built (M17-B, the M17-A verifier's findings)*:

- **Marks never reach stored content.** A drag out of the frame (`dragstart`) carries the selection cleaned as text and
  HTML, as a copy does, and both drop the tail of a mark a selection starts inside (its digits up to the closing
  `U+2064`, which `stegaClean` can't tell from text: `cleanSelectedText` in `marks.ts`). As a safety net the core drops
  every well-formed mark (one that decodes to an address) from text, link fields, rich-text text nodes and rich text's
  attributes (a link's `title`, `href`, `anchor` and `query`, a heading's `id`, a code block's `language`) on every write
  (`Stega.Unmark` in `FieldValues`, `ValueNormalizer` and `RichTextValidator`, free for a value without `U+2064`), and one that taking
  out another brings together, so no stored text holds an address (the fixtures' `nested` cases; each text of a rich-text
  value is read by itself); junk is kept, as text
  someone may have meant.
- **The codec** keeps a byte order mark at an address's start in both copies (the TS decoder with `ignoreBOM`; a
  fixture case). The client's own clean rule (`withoutMarks`, `packages/client/src/marks.ts`; the client can't import
  `@aronia-cms/preview`, which depends on it) runs the fixtures too, so the rule is written three times on one set of
  fixtures.
- **Regions.** A marked text node whose parent is an inline formatting element (`strong`, `em`, `a`, `code`, …) that
  starts a block (`p`, `h1`–`h6`, `li`, `blockquote`, a table cell, …) makes the block its region, so rich text's first
  bold words aren't a region narrower than the paragraph; a link among others (`<nav><a>…</a><a>…</a></nav>`) stays
  its own (`regionElement`). The index lets go of elements that left the page as mutations remove them, and the overlay
  watches the page for marks only in the admin's pane or when the page had marks at mount.
- **Tests.** `StegaTests` covers the never-marked cases on the test model (`[Hidden]`, `[Unique]`, `[Stega(false)]`,
  `[Format]`, lists of text by the list's path, a rich-text component's fields by key, code blocks), a read token with
  the header, and search, the tree and routes (marks only in fields they select; `sys`, snippets and routes never);
  `GraphQLProperties` compares REST and GraphQL with marks on for half its previews.

### Editing on the page

*M17-B, M17-C*: in the admin's pane the page follows the form as an editor types, and plain text can be edited on
the page itself. Both go through the admin's editor session: the site never writes, and its preview token stays
read-only ([13](13-admin.md#on-the-page)).

- **The form to the page (M17-B).** While an editor types in a plain text field, the admin posts `{ type:
  "aronia:patch", version, entry, locale, path, previous, value }` (at most once per animation frame; `previous` is
  the value the field showed before). The overlay replaces the text of every text node marked with that address that
  holds the previous value and nothing else (surrounding whitespace aside), keeping the mark, and of every
  `data-aronia` element naming the field whose only content is unmarked text holding it; other places the value shows
  (cut, reformatted, inside a longer text, in an attribute) wait for the server's render after the autosave, which
  then replaces the patched text with what the server rendered. A node it patched keeps following while it holds the
  previous value or one the field has had in the page's patches; a value the form goes back to without typing (a held
  change discarded) is patched back where a patch had changed the page. A patch is accepted only from the admin
  origin, as a highlight is.
- **The page to the form (M17-C).** A **double-click** on a region the overlay can edit, or Enter on one with keyboard
  focus, turns it into an editor in place (`contenteditable="plaintext-only"`); a single click still focuses the form
  as before. A link is followed on a plain click, in the pane as on the site (since M17-C3), and its text isn't edited
  in place; Alt-click (Option-click) or Alt+Enter on any region, a link included, focuses its field instead. A region can be edited when it is a marked text node (or a
  `data-aronia` element) holding exactly the field's text, its field is one the admin says it can take on the page
  (`aronia:ready`'s reply, below), and its entry and locale are the form's. Typing posts `{ type: "aronia:edit",
  version, entry, locale, path, value, phase: "input" }`; Enter (Ctrl/Cmd+Enter in a multi-line field, where Enter is
  a new line) or leaving the region posts `phase: "commit"`, Escape posts `phase: "cancel"` with the value it started
  from and puts it back; a commit carries the final value. A paste is plain text. While a region is being edited the
  bridge holds back refreshes for the whole document and refreshes once after the edit ends, and patches skip only the
  region being edited. The admin takes one edit on the page at a time, bound to its field: a `start` opens it only
  while the frame's message follows a person's activation there (as for `aronia:focus`), each `input` needs that
  activation too and is taken only for the open edit's field, and its `commit` or `cancel` needs none (after a blur
  into the admin there is none left) but writes only while the field still holds what the page last set. A new load of
  the page, the frame going away, or the form changing entry, locale or layer ends an open edit. The risk accepted: a
  framed site's script can type into the field the person is editing while they edit it there; it writes drafts only,
  visible in the form as it happens, and undone through the history.
- **Other entries.** A region whose entry or locale isn't the form's (an author's name on an article) isn't editable
  in place: double-clicking it focuses its field, which opens that entry's form at the field as today.
- **Protocol version 2.** M17 bumps the protocol: every message carries `version: 2`, and the admin and the overlay
  speak only that (every package ships at one version). `aronia:ready` carries `features` (`["stega", "patch",
  "edit"]` from this overlay); the admin replies with `{ type: "aronia:fields", version, entry, locale, editable: [{
  path, label, multiLine }], messages }` naming the open form's fields it accepts edits for (labels and the overlay's
  announcements in the admin's language), sent again when the form changes entry, locale or layer, or what it may
  write changes.
- **Pointing (M22-A).** `{ type: "aronia:point", version, on }` (admin to preview) asks the overlay to
  outline regions under the pointer and send the next one clicked (or chosen with Enter) as `aronia:focus`, without
  following a link or starting an edit; Escape or `on: false` ends it. An overlay that supports it names `point` in
  `features`. The admin's full-screen preview uses it for the assistant ([13](13-admin.md#full-screen-m22-a)).
  *As built*: `PREVIEW_FEATURES` is `["stega", "patch", "edit", "point"]`; while pointing the overlay marks the page
  (`data-aronia-pointing`, a crosshair), outlines regions (one on a link too), swallows presses, releases (`pointerdown`, `mousedown`,
  `pointerup`, `mouseup`, in the window's capture phase, so the page's own handlers don't run), clicks and double-clicks (no link
  followed, no edit started; an edit can't start while pointing) and posts the region clicked, or the focused one on
  Enter, as `aronia:focus`; pointing stays on until a region is chosen, `on: false` or Escape, and Escape also posts `{ type:
  "aronia:point", version: 2, on: false }` to the admin so its state follows (`readPoint` in `bridge.ts`;
  `test/point.test.ts`).
- **Opening fields (M23)**: [Fields opened over the page](#fields-opened-over-the-page).

*As built (M17-B)*:

- **Version 2 everywhere.** `PREVIEW_PROTOCOL_VERSION` (`@aronia-cms/preview`) and the admin's `PROTOCOL_VERSION` are
  2; `aronia:ready` carries `features: ["stega", "patch"]` (`PREVIEW_FEATURES`; `edit` comes with M17-C), and the admin
  posts patches only to an overlay whose last `aronia:ready` named `patch` (a new frame element says again).
- **The message** is `{ type: "aronia:patch", version: 2, entry, locale, path, previous, value }`: `previous` is the
  value the field showed before the change, so the overlay can tell a node holding the field's value from one holding a
  longer text that ends with it (Astro writes `By {author}` as one text node); `locale` is null for an entry without
  variants, whose fields read the same in whichever locale the page shows. The admin posts at most once per animation
  frame per field (a frame's keystrokes are one patch, from the value before the first to the value after the last;
  nothing when it is back where it started), from the form's row (`FieldRow`), for editors registered with `patches:
  true` (the plain `text` editor) on a field without a format, and only for the editor's own changes.
- **What the overlay patches** (`patch.ts`): a text node marked with the field's address that holds one marked piece
  (no other address, nothing after the mark but whitespace) whose text, surrounding whitespace aside, is `previous`
  (its whitespace and mark kept); and an element whose `data-aronia` names the field and whose only child is a text node
  without marks holding `previous` (a front end that marks with `editable()`, or with stega off). A node it patched
  keeps taking the field's patches, even after a refresh rendered a saved value into it in place (as React does), so the
  page keeps following while the editor types on past an autosave; a page rendered anew (a new node) waits until the
  form's value and the node's agree again. Everything else waits for the server's render. The overlay writes text only
  as a person types in the admin, long after hydration.
- **Tests.** `patch.test.ts` and `stega-overlay.test.ts` (the overlay), `preview-pane.test.tsx` (the pane on the fake
  host: patches gated by `features`, coalesced per frame, a component's field by key, none for a field with a format),
  and `e2e-admin.sh`'s `pageFollowsFlow` (`E2E_ONLY=m17b`): typing in the article's Heading changes the pane's page
  while the autosave's write is held back, and the refreshed page agrees once it lands; screenshots in
  `artifacts/admin-shots/m17-b/`.

*As built (M17-C)*:

- **Starting.** In the admin's pane only, with the admin's last `aronia:fields`: a `dblclick` on a region, or Enter on
  a focused element that is one (a link holding a field's text; Enter edits instead of clicking it). A region can be
  edited when its text node holds one marked value (nothing after the mark but whitespace) and is its element's only
  content (comments and whitespace aside), or it is a `data-aronia` element whose only content is unmarked text; its
  entry is the form's, its locale the form's (any for an entry without variants: `locale: null`), its path in the
  fields. A single click on a region that can be edited focuses its field once the double-click time (500 ms, Windows' default) has
  passed without a second click (the form taking the focus during a double-click would end the edit it starts); any
  other region's click focuses at once, as before. Otherwise single clicks are as before M17-C: in the pane a click on
  a region focuses its field and a link there doesn't navigate.
- **The page's DOM** (`edit.ts`'s `InPlaceEdit`): the region's element gets `contenteditable="plaintext-only"` (or
  `true` where the browser doesn't take it, kept plain by the handlers: pastes, drops and formatting input),
  `role="textbox"`, `aria-label` (the field's label), `aria-multiline` for a multi-line field and
  `data-aronia-editing` for the edit's length; its children are set aside except the text node, whose data becomes
  the bare value, so the caret can't land inside the invisible mark. When the edit ends the same children go back,
  the text node holding the template's whitespace, the new value and the mark, and the attributes are put back as they
  were: the framework finds the nodes it rendered (React writes into the same text node on its next render). The value
  is the element's text with `<br>` and inserted blocks as line breaks, marks removed, and no-break spaces a browser
  wrote as spaces (unless the value had its own).
- **The messages.** `aronia:edit` has a fourth phase, `start` (with the value it starts from), so the admin marks the
  field's row at once; then `input` per change, and `commit` (Enter, Ctrl/Cmd+Enter in a multi-line field, a blur) or
  `cancel` (Escape, the start value put back). A paste inserts the clipboard's plain text cleaned of marks (on one line
  in a single-line field). While a region is edited, `aronia:patch` skips it (other places showing the field follow the
  admin's patches), and the bridge holds refreshes for the document (`holdRefreshes`); the held one runs 400 ms after
  the edit ends (a change event meanwhile, the commit's write, resets the timer, so it is one refresh). The edited node
  then follows the form's patches as one patched does.
- **Announcements.** The overlay has a live region of its own (`#aronia-live`, `role="status"`); `aronia:fields`
  carries the admin's sentences with a `{label}` placeholder (`start`, `startMultiLine`, `commit`, `cancel`), and the
  overlay says them as an edit starts and ends; without them it says them in plain English (it has no catalogue).
- **The admin** (`PreviewChannel.fields`, `allowsEdit`; the editor's `onPageFields`): the fields are the open form's
  whose editor has `onPage` (the plain `text` editor) and no format, walking objects and components by key, none
  `[ReadOnly]`, retired, computed, hidden or without the field's permission, and none at all while the form is
  read-only (no write permission, someone else's lease). An edit is taken from the frame's window and origin for the
  last fields sent; `start` and `input` need the person's activation in the frame (as `aronia:focus` does), and since
  M17-C2 an edit is bound to the one field an activated `start` opened (below). Values go through the form's `set` (the slug following the title, autosave as
  patches), and the admin patches the page's other places from the value before.
- **Regions (the M17-B verifier's finding).** Only a mark that opens its text node (a rich-text block's) climbs from a
  formatting element to its block (`regionElement`, `opensWithMark`); in `<p><a>{author.name}</a> wrote this</p>` the
  author's region is the link.
- **Tests.** `edit.test.ts` (the overlay: starting, Escape, commit, multi-line, paste, Enter on a focused link,
  `data-aronia` elements, the cases that can't be edited, other entries, patches skipping the region, refresh holds),
  `patch.test.ts` (a node a later render reformatted is left alone), `preview-pane.test.tsx` (the fields message,
  edits accepted and refused, cancel, a discarded held change patched back), `StegaTests` (mark-only text nodes,
  Markdown and list-item `ops` writes, a block's mark first) and `e2e-admin.sh`'s `E2E_ONLY=m17c`.

*As built (M17-C2, the M17-C verifier's findings)*:

- **One edit, bound to its field.** The editor keeps one open page edit (`pageEdit`: path, start, last value). Only an
  activated `start` opens it (closing any other); `input` needs the activation and the open edit's path (no edit is
  begun by an `input` any more, so a script can't write another field while the person's activation lasts);
  `commit` and `cancel` need the open edit's path but no activation, and set the field (the commit's value, or the
  start) only while it still holds the page's last value (or the start, before any input): typing in the form since
  wins. The pane calls `onPageLoad` on every `aronia:ready`, on a new link or reload, and when the frame element goes
  or changes, which ends the open edit (the row's "Being edited on the page" goes); the form remounts per entry,
  locale and layer, which drops it too.
- **The commit carries the final value.** `InPlaceEdit.end("commit")` no longer posts a last `input` first (the admin
  would drop it after a blur into the admin, no activation left); the commit's value is what the admin writes.
- **Double-click time** is 500 ms (`DOUBLE_CLICK_MS`, Windows' default), so a slower second click still edits. Since
  M17-C3 the admin waits it out, not the frame (below).
- **A block's mark has the block's box.** A mark that opens its text node (a rich-text block's, `MarkRegion.opens`)
  is boxed as its region's element (the block), not as the mark's zero-width span; where it and a mark's own text
  inside the block both hold a point (an inline component's appended mark), the inner one wins (`MarkIndex.at`).
- **Fixtures.** `tests/fixtures/stega/cases.json` has `encodeBefore` (`stegaEncodeBefore`, `Stega.MarkBefore`) and
  decode cases with a mark at a text's start, run by `StegaFixtureTests`, `stega.test.ts` and the client's
  `marks.test.ts`.
- **An edit's end** (a review's finding): an edit in place ends, cancelled, when an `aronia:fields` no longer offers
  its field (another entry or locale, read-only, a lease taken: `offers`, shared with `findEditTarget`), on a
  client-side navigation, and when a re-render takes its element off the page; the held refreshes are released, and
  a node that left the page isn't followed.

*As built (M17-C3, links in the pane)*: with stega on, nearly every link sits in a region (menu labels, breadcrumbs,
list headings, every rich-text paragraph), and since M13 a click in a region took the click: the pane couldn't
navigate. Now:

- **A plain click on a link follows it**, in the pane as on the site (`a[href]` around the target; the pane then
  opens that page's form, as going to another page always did). Text beside the link still focuses the region's
  field, and buttons in a region still don't act. Enter on a focused link follows it too.
- **Alt-click** (Option-click on a Mac; the click is taken, so neither the link nor a download runs) on any region,
  a link included, focuses its field at once; **Alt+Enter** does it for the region with keyboard focus.
- **A link's text isn't edited in place** (a double-click's first click has followed it): it is edited in the form.
  Plain text beside the link in the same region still edits on a double-click.
- **The hint.** Over a link that holds a field (an attributed region around it or a mark in it), the overlay shows
  a small label beside the link's last line (below it where the line has no room) instead of the region's outline, with the admin's words from `aronia:fields`
  (`messages.linkHint`, "Option-click to open its field" on a Mac, "Alt-click …" elsewhere; plain English without
  them); holding Alt shows the region's outline as for a click on it and hides the label. A link holding no field gets
  neither.
- **The double-click wait moved to the admin.** The frame posts a region's `aronia:focus` at once on a click (none for
  a double-click's second click), while the click still counts as the person's; for a field the page can edit (the
  overlay edits, and the field is in the last `aronia:fields`) the pane holds the focus for `DOUBLE_CLICK_MS` (500 ms)
  and drops it when an edit's `start` arrives. When the frame waited, the admin could find the click no longer counting
  (the frame without the focus: the preview sheet's, after it opened) and dropped the focus.
- **Shared components** are left out of the page's fields (`onPageFields`): their fields are their own entry's. A click
  on one opens its own entry's form at the field (their marks and `Edit`/`editable.component` attributes carry the
  shared entry's address); they aren't edited on the page.
- **Tests.** `overlay.test.ts` (a link followed, text beside it focusing, a button held, Alt-click on attributed and
  marked links; the hint and Alt), `edit.test.ts` (Enter follows a link, a double-click doesn't edit it, Alt+Enter
  focuses), `page-fields.test.ts`, and `pageEditFlow`'s links step (a breadcrumb followed and the form following it,
  the hint, Alt-click opening a listed article's Heading through `aronia:focus`).

### Fields opened over the page

*M23.* In the admin's full-screen preview a field that isn't plain text opens over the page, beside its region
([13](13-admin.md#editing-fields-in-full-screen)). The overlay says what the person asked for and where the region is; the
admin draws the field and writes. It is a feature of protocol version 2, not a new version: an overlay that does this names
`open` in `aronia:ready`'s `features`, and an admin that opens fields says so in `aronia:fields`. Without both, each side
sends exactly what it sent before, so a site on an older package and an admin on an older one both keep working: the click is
a focus, and the admin offers the editor.

- **The admin offers it** with `open` in `aronia:fields`: `"double"` (a double-click or Enter opens) or `"tap"` (a phone: the
  admin opens it from its own bar, and `editable` is empty, so nothing is edited in place). `messages.followHint` is the
  link's hint, below.
- **The page asks** with `aronia:focus`, which then also carries `rect` (the region in the frame's viewport, `{ x, y, width,
  height }`, or null) and, when the field is to open at once, `open: true`: a double-click or Enter on a region that isn't
  edited in place, Alt-click or Alt+Enter on any. The admin takes it as any focus, only while it follows the person's
  activation in the frame.
- **The admin says which field is open**: `{ type: "aronia:opened", version, ref: { entry, locale, path } | null }`, sent again
  after a new `aronia:ready`.
- **The page says where its region is**: `{ type: "aronia:region", version, entry, locale, path, rect }` at once, and whenever
  it has moved (scrolling, a resize, a render), with a null `rect` while the page doesn't show it. Of several regions with one
  address it follows the one the person clicked, or after a render the one nearest to where that was. With `ended: "away"` the
  person clicked outside every region; with `ended: "escape"` they pressed Escape on the page. The admin decides what either
  means. A highlight of the open field doesn't scroll the page while its region shows; a frame that gets smaller scrolls it
  back into view.
- **Links on a phone.** There is no Alt-click there, so with `open: "tap"` the first tap on a link that holds a field of the
  page's own entry selects the field, with a hint ("Tap again to follow the link", announced too), and the next tap follows
  the link. Links holding another entry's fields, or none, are followed at once, so menus and cards work as on the site.
- **What a front end marks is what opens.** Text finds its field from its [stega mark](#stega); an image, a link, a list or
  formatted text as a whole needs `editable()` (or `data-aronia`) on an element that has a box. A value nothing marks is
  reached by its nearest marked text, by **All of {list}**, or in the editor. The samples mark the article's lead image and the
  banner's link.

*As built*: `bridge.ts` (`PREVIEW_FEATURES`, `readOpened`, `RegionMessage`), `edit.ts` (`readFields`' `open`) and the admin's
`editor/preview/link.ts`, which change together; `test/open.test.ts`. A highlighted `data-aronia` region is outlined whatever
the hover rules say (its outline was transparent before), and with `open: "tap"` only the highlight is outlined
(`data-aronia-taps` on `<html>`), as a touch leaves what it last touched hovered.

### Browsing the page

*The admin redesign's B1.* In the admin's **Browse** mode ([13](13-admin.md#modes)) the previewed page works as it does on the site. The
admin says so with `{ type: "aronia:browse", version, on }`, and again after every `aronia:ready`. It is the `browse` feature of protocol
version 2: the admin sends it only to an overlay that named it in `features`.

While `on` is true the overlay outlines no region under the pointer, gives none a pointer cursor and sends no `aronia:focus`. A click does what the page does with it. A region the admin highlights is still outlined. While the person
points for the assistant (`aronia:point`) the regions are there, whatever the mode.

An overlay without the feature keeps its regions. The admin then ignores its focus messages while the person browses, and sends it no
fields, so nothing opens and nothing is edited in place.

*As built*: `readBrowse` in `bridge.ts` and `PreviewChannel.browse` in the admin's `editor/preview/link.ts`, which change together;
`test/browse.test.ts` and the admin's `test/stage.test.tsx`.

### Field hints

*Preview-only placeholders for empty fields.* A preview read that sends `Aronia-Hints: 1` gets `sys.hints` on each
shaped entry document ([06](06-api.md#field-hints)): the label, placeholder and kind of its empty selected fields that
declare a placeholder, keyed `{entryId}:{path}` (a shared component's own entry and path from its root; the same
address rule as [visual editing](#visual-editing), without the locale). The adapter's helpers render a hint only in
preview and only where the map has the path; outside preview, or when an older host sends no map, they render nothing,
so published HTML is unchanged and carries no attribute, element or inline style.

- **Helpers.** Core helpers resolve a field's typed path through the same scope `editable()`/`Edit`/`EditScope` use:
  `@aronia-cms/react`'s `FieldHint` (`<FieldHint of={entry} field="heading" />`, or `of={edit}` in a component view),
  `@aronia-cms/astro`'s `FieldHint.astro` (the same props; `of` carries `hintFor`'s map), and `Aronia.Razor`'s
  `<span>` fragment from `@Hint(a => a.Heading)` on `PageTemplate<T>`/`ComponentView<T>` or
  `@Hint(entry, a => a.Heading)` for an `EntryRead<T>` in a listing. Each renders one `<span class="aronia-hint"
  data-aronia="{entry}:{locale}:{path}" data-aronia-hint data-kind="{kind}" role="note"
  aria-label="{label}: {placeholder}">{placeholder}</span>`, with no `style` or script; tests pin those attributes in
  `tests/fixtures/hints/render.json` and the samples and starters use them.
- **Kinds.** `text` (null or `""`), `richText` (an empty document), `asset` (null), `components`/`component` (an empty
  list or null); other kinds stay out, and `[Hidden]`, `[Retired]`, `[ReadOnly]` and fields the reader can't see get no
  hint. A field with a visibility or a missing permission is absent from the document and never mistaken for empty;
  write grants aren't consulted (clicking a field the form can't write still shows its refusal).
- **Overlay.** The hint is a region like any other: clicking it focuses its field (`aronia:focus`), Alt-click copies the
  `aronia get` command outside the pane, and a double-click or Enter edits a plain-text field in place from `""` (the
  hint text is never its value; a commit non-empty removes the hint's markup and leaves the typed value, while Escape
  or an empty commit restores the hint). `aronia:patch` hides a hint when the form types a value and restores it when
  the value clears; a patch never treats a rich-text, asset or component hint as text, and an empty patch leaves a
  hint as it is; the server's next render replaces either. In a comparison frame (`compare=1` in the link fragment,
  sent by the admin's compare route) the overlay marks `<html data-aronia-compare>` and its injected sheet hides
  `.aronia-hint`; a static picture (`static=1`) appends a plain `.aronia-hint{display:none!important}` sheet and
  draws no stream or overlay. Hints add no preview protocol message or version.
- **Style.** The overlay's injected sheet (inside `@layer aronia`) keeps `.aronia-hint` `display: inline-block;
  max-width: 100%` in every state, so a hint being edited keeps its box and the page doesn't jump under the caret.
  `:not([data-aronia-editing])` gives it the full-strength current text colour, italic, a dashed underline on text
  hints and `-webkit-user-select: none; user-select: none`, so hint text doesn't pass for the site's prose or get
  copied with it. The `asset` and `components` rule wins over it with a flex frame. While the element is being edited
  in place (`data-aronia-editing`) the colour, italic, underline and selection style do not apply. The sheet reads the
  site-overridable custom properties `--aronia-hint-color` (default `currentColor`), `--aronia-hint-border` (default
  `currentColor`), `--aronia-hint-height` (default `8rem`) and `--aronia-hint-radius` (default `6px`). There is no
  inline style; the site's CSP admits the overlay's style element as it does for outlines.
- **Language.** The preview token's language (`preview.createToken` takes the person's shown language; the admin
  includes it in its token key and remakes its tokens when the UI language changes) chooses labels and placeholders
  with the per-key fallback to the model's `[Display]` text; a preview opened in a tab of its own shows hints too,
  in the token's stored language.
- **Tests.** `PreviewSiteTests` (Razor), `packages/react/test/hints.test.tsx`, `packages/astro/test/loader.test.ts`,
  `packages/preview/test/hints.test.ts`, the admin's token tests and `e2e-admin.sh`'s `E2E_ONLY=hints` (preview
  placeholders, click, in-place edit from empty, patch hide/restore, rich text focus, the own-tab preview, axe inside
  the preview frame, compare and static frames without hints, Norwegian/dark/phone screenshots).

### Comparing two frames (M24)

*M24.* The admin's compare route (planned, M24-A2) shows a changeset's page before and after in two frames side by side
([13](13-admin.md#comparing-on-the-pages-m24), [12](12-roadmap.md#comparing-a-changeset-on-its-pages-m24),
[plan](../plans/m24-compare.md)). Like M23's `open`, it is a feature of protocol version 2, not a new version: an overlay that does
this names `compare` in `aronia:ready`'s `features`, and without it each side sends exactly what it sends today.
The admin's compare links carry `compare=1` in the fragment beside `static=1` for pictures, which the bootstrap keeps
in the slot state; a comparison overlay hides field hints ([above](#field-hints)).

- **The admin outlines** with `{ type: "aronia:outline", version, entries: [{ entry, paths?, blocks?, current?, currentPath? }],
  style, labels }`: the regions of each entry at those paths (the admin names the changed paths only; without `paths`, all of
  the entry's) are outlined, `solid` or `dashed`, with one label per entry (`labels` maps an entry's id to its label; an entry
  without one gets none), above the right end of the entry's first region, clear of the text a region usually starts with, and
  inside it only at the page's top edge. A region found twice (an attribute and the mark in its own text) is drawn once. A path
  with no region of its own outlines the closest region around it, as a highlight does. The overlay finds regions from
  `data-aronia` and stega marks, so an entry is outlined where it renders on another entry's page too (an author card on an
  article, article cards on a listing), and leaves out a region inside one of the entry's it already outlines. `blocks` (at most
  64, read strictly) names changed blocks inside a field's region as `{ path, text, occurrence }` — `text` a fingerprint of the
  block's, list's or table row's text without stega marks, whitespace collapsed, at most 64 characters, `occurrence` the match
  among the field's same-text blocks — and `current` indexes the one being reviewed on this side; the admin sends each side
  only the blocks it has (a one-sided block marks nothing on the other side) and past 64 sends a window around the current one.
  `currentPath` names a changed field or rich-text component (`body[k:q]`) whose own regions are the current one when it has no
  block fingerprint: the admin adds it to `paths` beside the field's other changed paths instead of the field's whole path, so
  a changed component beside another changed block still outlines its own region. The overlay finds the block-level elements
  inside that field's region whose text matches, and outlines them faintly, the current one stronger; a block not found falls
  back to the field's region outline only (never filled, even when current). The outlines are a set of their own, apart from
  the highlight, drawn again after each render and on a resize, and on any scrolling — the page's own too, so an outline in a
  sticky or fixed element follows it, at most once per animation frame and re-measuring only the regions already found. An
  empty `entries` clears them. It is accepted only from the admin origin, as a highlight is, and it is the admin's cue: the
  page sends no `aronia:scroll` before one came. A reference shown only through a stub's title (a byline) has no mark and
  isn't outlined. A site can recolour them with `--aronia-compare-after-color` and `--aronia-compare-before-color`. An overlay
  that names only `compare` (not the additive feature `blocks`) gets the outline without blocks, `current` or `currentPath`,
  and the old scroll target, keeping the field's whole outline, so older packages keep working beside a new admin; a new
  overlay keeps reading an older admin's messages.
- **The page says where it is** with `{ type: "aronia:scroll", version, anchors, ratio }`, at most once per animation frame and only
  within about 600 ms of the person's own wheel, touch, key or pointer gesture in that frame, so two frames never echo each other.
  Only the page's own scrolling is said, not an element's inside it. `anchors` (at most 24) are
  `[{ entry, path, occurrence, text, offset, height }]`: regions around a reference line 30 % down the viewport (clear of sticky
  headers), changed or not: those across the line (smallest first), the nearest above and below it, and a few further away at
  doubling distances, so a region both pages share is found past a long stretch only one of them has. Each is the `occurrence`th of
  that address on the page in document order, with where the line is from its top (`offset`, signed CSS pixels: negative while
  the region is below the line) and its `height` in CSS pixels. A whole rich-text field is one region, and every block's mark has
  its path, so a block also carries `text`, a short fingerprint of its text (without marks, whitespace collapsed, at most 64
  characters), to be told apart; a region holding others carries `text: null`. A region inside a sticky or fixed element
  isn't an anchor, since it doesn't scroll with the page. `ratio` is how far down the page is, from 0 to 1.
- **The admin moves the other frame** with `{ type: "aronia:scrollTo", version, anchors, ratio }`: the overlay finds each anchor on
  its page (the same address and text, nearest in occurrence, else the same address and occurrence) and maps the other page onto
  its own through the tops and bottoms found, as a diff viewer does: the line goes between the nearest point found at or above it
  and the nearest below it, in proportion, so inside content both pages share the same pixel is at the line, and while the other
  page is in a stretch only it has, this one holds at the last region they share; past the last one found, as far past it. A find
  is sure when its text matched, or when its address is the only one of its kind (a changed heading); others count only where a
  side has no sure one. With no anchor found it goes to the ratio. It scrolls at once rather than smoothly (`behavior:
  "instant"`, whatever the site's `scroll-behavior`), applies it again while the body resizes for about a second (images that load
  late), and sends no `aronia:scroll` for a scroll it made itself. With `entry` (`{ …, anchors: [], ratio: 0, entry, path?,
  block? }`) it brings that entry's field (`path`, else its first outlined region, else its first region) into view instead, its
  top 15 % down the viewport, and stays put on a page without one: the admin's way to show what a pick in its rail or a step
  through its changes is about. `block` (the same `{ path, text, occurrence }` as in an outline, only to an overlay naming
  `blocks`) names a changed block to bring into view; when it isn't found, or the block exists on one side only, the admin names
  the nearest kept block before it on the other side and the overlay falls back to the field's region.
- **Without `compare`** the admin posts `aronia:highlight` of the selected entry to that frame and doesn't sync its scrolling.
- **Two sessions in one tab.** Each frame has a slot of its own, the tab's slot with `a` or `b` after it, so the two frames'
  cookies never overwrite each other ([The admin preview pane](#the-admin-preview-pane)). Two frames of one site in one tab also
  share the site's `sessionStorage`, so the bootstrap writes its slot state to the frame's `window.name` too, as `aronia:preview=`
  and the state's JSON (it is per frame and kept across navigation), and reading the slot state looks there first. A frame whose
  name the site or its embedder set (without the prefix) keeps it, and reads `sessionStorage` as before. The selector cookie stays
  last writer wins, for loads that name no slot. An overlay that predates this keeps its slot state in `sessionStorage` only, so
  whichever of two frames of a site bootstrapped last would decide the slot both read (the stream, the fetches' header, reloads
  and navigations): Before would show After after the first edit or click. So the admin loads a second frame of a site only once
  a first said `aronia:ready` naming `compare` (`editor/preview/support.ts`, which any frame of the site teaches, the pane's
  included, for the page's life); for an overlay that doesn't, it shows one frame of the site at a time, and says the site's
  packages should be updated.
- **Pictures of pages.** The changeset page's small before and after pictures (M24-C) are frames loaded with `static=1` in the
  preview link's fragment (`previewLink`'s `static` option). The bootstrap keeps it in the frame's slot state; the bridge then opens
  no stream, and the overlay draws nothing, while the frame's requests still name its slot. It says one thing: an
  `aronia:ready` naming `compare` and `static` (`STATIC_FEATURES`), once, to an admin origin the host confirms (the pictures' links
  name the admin's origin, as the pane's do), so the admin knows the site keeps its frames apart. They are loaded lazily,
  only while on screen and at most three pairs live (the admin's `PictureBudget`): each live frame holds the preview stream open, and over HTTP/1.1 a browser allows six connections
  a host, shared by every admin tab, so a seventh frame's requests stall. They use the compare route's slots (the tab's with `b`
  and `a`): the two are never on screen at once in a tab. An overlay that predates the flag ignores it, and that frame is live and
  keeps one slot state per tab, so until a frame of the site said `compare` only the first pair's first frame loads; for an older
  overlay the pictures give way to a note that the site's packages should be updated.
- **What the frames read.** An open changeset's before frame previews what is published only, with a token made with `published:
  true`; its after frame previews the changeset as the pane does. A published changeset's frames each read a version overlay
  (`versions: { changeset, side }`, [06](06-api.md#comparing-a-changeset-m24), since M24-B1); both read as previews do, so members-only
  content shows, and the visibility is today's on both sides. The handshake's check answers `published` (and since M24-B1
  `versions`) beside `changesets` and `shared`, and `PreviewSession` carries it as an optional field; an adapter that doesn't know
  it previews the same pages, since the Query API reads by the token, not by what the adapter understood.

*As built (M24-A1)*: the protocol, the per-frame slot state, the static flag and published-only tokens; version overlays came with
M24-B1 (`PreviewSession.versions` in `@aronia-cms/preview`'s `server.ts`, `{ changeset, side }` or absent) and the route with M24-A2. The messages are `compare.ts` (`readOutline`, `readScrollTo`, `fingerprint`) and `bridge.ts` in
`@aronia-cms/preview`, and the admin's `editor/preview/link.ts` (`PreviewChannel.outline` and `scrollTo`, `readPreviewMessage`'s
`scroll`, `previewLink`'s `static`), which change together with this page. The bootstrap's script is written twice, in
`server.ts` and `Aronia.Razor`'s `PreviewRules`, and pinned by `tests/fixtures/preview/cases.json`. The tests are
`test/compare.test.ts` and `test/slots.test.ts` in the preview package and `test/compare-link.test.ts` in the admin (including
changed blocks, their cap and the older/newer pairing both ways). The Razor overlay has it once `packages/razor` is built
again, and the React and Astro adapters re-export the overlay.

## Rich text

The review UI (M8-C) renders a changeset's rich-text changes with `@aronia-cms/react`'s `RichText`, one top-level block at
a time, so a reviewer sees what the site will show, with removed and added blocks marked (a longest common
subsequence over the blocks' canonical JSON); internal links in drafts name their entry instead of linking.

[ADR 0007](../adr/0007-portable-rich-text-ast.md). Rich text is stored and returned as **ProseMirror-shaped JSON
under a schema Aronia owns**. The JSON structure (`type`, `content`, `text`, `marks`, `attrs`) and the node and mark
names follow ProseMirror and TipTap's standard set, so TipTap and other ProseMirror editors read and write it with no
converter. Aronia defines which nodes, marks and attributes are allowed, versions that list, and validates every save
against it. TipTap's own export format is not the contract.

```json
{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [
  { "type": "heading", "attrs": { "level": 2, "id": "intro" }, "content": [ { "type": "text", "text": "Intro" } ] },
  { "type": "paragraph", "content": [
    { "type": "text", "text": "Read " },
    { "type": "text", "text": "the guide", "marks": [ { "type": "link", "attrs": { "kind": "internal", "ref": { "id": "0195…", "type": "article", "sys": { "url": "/en/guide" } }, "anchor": "install", "query": "tab=all", "url": "/en/guide?tab=all#install" } } ] }
  ] },
  { "type": "component", "attrs": { "key": "Q81m", "componentType": "hero", "fields": { "headline": "Inline hero" } } }
] }
```

- **Nodes:** `paragraph`, `heading`, `bulletList`, `orderedList`, `listItem`, `blockquote`, `codeBlock` (with a
  language), `table` (`tableRow`, `tableHeader`, `tableCell`), `horizontalRule`, `hardBreak`, `text`, and Aronia's
  own `component` node for embedded components.
- **Marks:** `bold`, `italic`, `underline`, `strike`, `code`, `subscript`, `superscript`, `link`.
  - Links carry either an internal reference or an external URL with a safe scheme, and an optional boolean
    `newTab`. `newTab: true` renders `target="_blank" rel="noopener"`; absent and `false` mean the same, and a stored
    link never has `newTab: false`. There is no free `target` or `rel`. React's `RichText` (`marks.link`) and Razor's
    `RichTextView` (`<Mark>`, with `RichTextMark.NewTab`) let a site replace the link mark to add an icon or a note for
    screen readers; `toHtml` and Astro's `RichText.astro` render the fixed markup, where a site can style
    `a[target="_blank"]` or add a note with CSS. An internal link's optional
    `anchor` and `query` hold no `#`, whitespace, control characters, `(`, `)`, `<` or `>` (a leading `#` or `?` is
    stripped), and are omitted when empty, never `null`; external links carry query and anchor in `href`.
  - Optional attributes are omitted when unset. Only `heading.id`, `codeBlock.language` and a cell's `colwidth` may
    be `null` (TipTap writes those defaults); `orderedList.start`, `colspan`, `rowspan` and a link's `title`, `anchor`,
    `query` and `newTab` are never `null`. The validator, the TS types and the renderers share the fixtures in
    `tests/fixtures/richtext` (`valid/` with the expected HTML and text, `invalid/` with the rejected pointer), so they
    can't drift apart.
  - A field can restrict which nodes, marks and components it allows (`[RichText(Allow = …)]`).
  - The validator enforces this when a draft is saved, and the generated TS type reflects it. As built, the TS type
    narrows the components and the top-level block nodes (`RichText<C, "paragraph" | "heading">`); marks and nested
    nodes are enforced when saved but not narrowed.
  - A component node can be shared (a standalone component entry, `attrs.ref`); reads resolve it to its entry's
    fields, so `attrs.fields` is typed like an embedded one's, with `attrs.sys.ref`.
- **No raw HTML node.** Embeds (video, map, a form) are component types with their own validated fields. Unknown
  nodes, marks and attributes are rejected on save. The format is structural, so it can't carry script. Storing raw HTML
  needs a large markup-safety layer in every client.
- **Internal links are references.** They are in the reference index, resolved to current URLs when read (the target's
  URL with their `query` and `anchor`, added as `url` beside `ref`; `ref.sys.url` stays the target's own URL), and
  survive moves. Renderers use `url` when present and fall back to `ref.sys.url` for a document from an older host.
  `url` is ignored on input.
- **Renderers are pure JS** with no DOM and no jsdom, so they run on edge runtimes.
  - `<RichText value={entry.fields.body} components={{ hero: Hero }} />` in React, Vue, Svelte and Astro.
  - Overrides per node and mark are typed, and the `components` map must cover every component type the field
    allows.
  - `toHtml`, `toPlainText` and `toMarkdown` are framework-free. `fromMarkdown` serves agents and imports.
    As built (M5-A), `@aronia-cms/richtext` has all four, with no dependencies. The Markdown is a GFM subset that maps onto
    the schema: ATX headings, paragraphs, hard breaks (`\` or two spaces at the end of a line; a soft break is a
    space), bullet and ordered lists (nested, with a start), block quotes and list items (a paragraph in a quote
    continues on a line without `>` and a paragraph in a list item on a line without the item's indentation, as
    CommonMark's lazy continuation; a lazy line is paragraph text at every level below, in lists as in quotes, and a
    blank line or a block of its own ends it. A line indented four or more spaces, but less than a list item's
    content, is read as if it were indented all the way to that content, so lists, fences, headings and quotes there are
    the item's own. In an item whose content begins with a quote or a list, such a line can only be lazy
    continuation text, unless it continues the item's quote with its own `>`. A table or a top-level `:::directive` straight after
    a quote or a list starts its own block), fenced code with a language, thematic
    breaks, pipe tables (the first row is the header), bold, italic, strike, inline code, links with titles,
    autolinks, `[text](aronia:<entry id>?<query>#<anchor>)` for an internal link, and directives for components (below).
    A **key link**, `[text](aronia:$routes)` or `[text](aronia:$routes#anchor)`, names the entry by a plan's key:
    `fromMarkdown(md, { keys })` resolves it (a function from key to id; on the server, a plan's apply,
    [08](08-agents.md#plans)), and without keys, or for a key they don't resolve, it keeps its text and is reported as
    `keyLink`. A key link's key has no whitespace, control characters or any of `#<>\()[]|` and the backtick
    (`isLinkableKey`); `#` starts an anchor, and because a key may hold `?` a key link is split at `#` only (a query
    belongs to the `aronia:<id>` form).
    `fromMarkdown(md)` returns `{ doc, unsupported }`: raw HTML and images stay as text, unsafe links lose the link,
    table alignment is dropped, and each kind is named in `unsupported`; Markdown has no syntax for a link's `newTab`,
    so it never sets it. `toMarkdown(doc, { component, internalLinks })`
    writes what reads back as the same document; underline, sub- and superscript marks, a link's `newTab`, heading ids
    and cell spans have no Markdown and are left out (their text stays), a component is a directive when one can say it (its key, fields
    that are one-line strings, numbers or booleans, and a body: `attrs.body` or its one field holding a document) and
    is otherwise left out unless a `component` renderer writes it (a shared one, list and object fields), and internal links are written as
    their resolved URL (`url` beside `ref`, or `ref.sys.url` from an older host), or as `aronia:` refs with `internalLinks: "ref"` for
    agents that edit and send back (with `keyOf`, a function from id to key, an entry that has a key is written as a key link with
    its anchor; a link with a query stays an `aronia:<id>?<query>#<anchor>` link), and a link's `newTab` is left out
    (`warnings: string[]` receives `newTab` when it was dropped). The shared fixtures (`tests/fixtures/richtext/markdown`: Markdown, document, `unsupported`, `roundTrip`, and `keys`
    for the key links' ids) are run by
    the TS tests (parse, Markdown → AST → Markdown, and AST → Markdown → AST) and by the domain core's own parser, and
    the valid AST fixtures carry their expected Markdown too. `toHtml` renders components through `components`
    renderers, internal links by their resolved URL, and a link's `newTab` as `target="_blank" rel="noopener"`;
    `toPlainText` takes a `component` hook.
    **Directives (since v1).** A component at the top level of a document is written as a container directive:

    ```markdown
    :::callout{#tip1 tone=tip title="Read this first" count=3}
    The body is **Markdown**, parsed like the rest.
    :::
    ```

    The opening line is up to three spaces, three or more colons, the component type, and optionally attributes in
    braces: `#key` is the component's key (so applying the same Markdown again keeps it), `name=value` sets a field.
    A value is quoted (`"…"` or `'…'`, a backslash before the quote or a backslash) or not; an unquoted `true`, `false`
    or number (up to 15 digits before and after the point) is that value, anything else a string, so `version="2"` is
    the string. The body runs to a line of at least as many colons (outside fenced code), or to the end; a body that
    holds a line of colons is written with more colons around it. The parsed component is `{ "type": "component",
    "attrs": { "key"?, "componentType", "fields", "body"? } }`, where `body` is the body as a document; a write puts it
    into the component type's first rich-text field (06). A directive inside a list or quote, or an opening line that
    isn't well formed (an unclosed brace, a repeated attribute, text after it), stays text and adds `directive`; a
    line of text that starts with `:::` is written as `\:::`. Lists, objects, references and shared components have
    no attribute syntax: such a component is sent as the AST.
    **Bounded input (M5-A2).** Both parsers are linear in their input whatever its shape: block quotes and list items
    nest at most six deep (`MARKDOWN_MAX_NESTING`; deeper markers stay text and add `nesting`), and a quote's or list
    item's open paragraph is tracked as its lines are read, so a lazy continuation line is read once, is marked as
    paragraph text, and never rescans the container. Brackets are matched on a stack as CommonMark does (a link can't contain a link and an image can't contain an image, the inner one wins; a
    link around an image keeps the image's alt text, which is the plain text it encloses), link destinations and titles
    are looked up in indexes of the text, emphasis delimiters wait on a stack with per-kind bottoms, and one sweep
    applies the marks. A document with more nodes than `maxNodes` (`fromMarkdown(markdown, { maxNodes })`,
    `MARKDOWN_MAX_NODES` = 50 000 by default, the server's `Aronia:RichText:MaxNodes`, which bounds a whole part, so the
    server converts against what is left of it; the document and a directive's body count) or that would cost more than `MARKDOWN_MAX_OUTPUT` (16 a node, a text node its text, 16 a mark plus a
    link's target) throws `MarkdownTooLargeError` as soon as it would, so padding (a 1 000-column table of one-cell
    rows) or copying (a long link target over thousands of text nodes) can't blow up. Whitespace is one explicit class in both
    implementations (`isMarkdownSpace`: tab to carriage return, space, U+0085, the Unicode space separators, U+2028 and
    U+2029; not U+FEFF), and `isSafeHref` is the validator's rule (an empty destination isn't a link; a
    protocol-relative one needs a host; one that browsers read as something else than it looks like, another host's
    written with `\` for a `/`, or a control character before it, isn't a link; `tests/fixtures/links/cases.json`, run by both). `fromMarkdown` also returns `issues`: each unsupported construct with its
    line, column (a tab counts as four) and top-level block. `markdown/adversarial/cases.json` builds inputs up to the
    server's 200 000-character limit from repeated parts (nested markers, unclosed brackets and destinations, delimiter
    runs, long whitespace, nested images and links, table padding), and both parsers must agree on each and parse it
    in time linear in its size. Rich text nests at most 20 levels and holds at most 50 000 nodes by default (the server's validator refuses deeper or larger documents).
    `RichText<C>` takes the union of component types a field allows, and has no `component` nodes when it allows
    none. `toHtml` also renders a link with an unsafe scheme as plain text, leaves out a span or list start that isn't a
    whole number, and renders no heading of a level other than 1 to 6, a second line of defence behind the
    validator (React's and Razor's `RichText` do the same). That goes for a link stored before the rule refused its address too: its text stays, and the
    entry's other fields can still be edited.

  As built (M6-B), `@aronia-cms/react`'s `<RichText value components marks nodes className>` renders React elements, the
  same markup as `toHtml` (checked against the shared fixtures): `components` maps each component type the field allows
  to a React component (what a [component view](#component-views) gets, and `node`), required exactly when the field allows any, so a missing one is a type
  error; `marks` and `nodes` override single marks and block nodes (a link override gets its `newTab`); internal links
  render by their resolved URL and unsafe links as text. `of` and `field` say where the text is, so its components'
  fields can be edited on the page.

  A renderer that sanitizes at render time pulls jsdom into server bundles through DOMPurify. Sanitizing happens on save here, so renderers
  only escape.
- **Lexical or another non-ProseMirror editor** would need a converter. That cost is accepted to avoid inventing a
  JSON shape.

## Images

- An asset stub carries everything needed to render an image without another request: `url`, `width`, `height`,
  `mediaType`, `alt` (localized), `focalPoint`, and a `placeholder` (a ThumbHash).
- **Transform policy.** A site configures allowed widths (buckets), formats and fits.
  - URLs within the policy need no signature, so browsers and static builds can build `srcset` freely.
  - Anything outside the policy needs a signature, which only server-side helpers can produce.

  This removes the split between "renders immediately" and "signed URL after hydration".
- **Named presets** (`card`, `wide`, `thumb`) are declared in code with their size, fit and formats. They appear in the
  manifest, are requested in `select`, and are always unsigned.
- `<Image asset={hero} sizes="(min-width: 60rem) 50vw, 100vw" />` renders a `<picture>` with AVIF and WebP sources,
  width-bucketed `srcset`, focal-point crops, intrinsic size (no layout shift) and an optional placeholder.
- An alternative transformer (imgproxy, Cloudflare Images, a CDN's image service) can be configured. The SDK then
  builds that service's URLs from the same stub.
- As built (M6-A), the server side an `<Image>` component builds on ([10 Platform](10-platform.md#media),
  [06 API](06-api.md#as-built-m6-a-assets-the-transform-policy-and-the-preview-check)):
  - the stub's `url` is `{base}/api/query/v1/assets/{id}/{name}?v={sha256[..12]}`, immutable (the URL changes with the
    file); `width` and `height` are the displayed size (after EXIF orientation); `focalPoint` is `{ x, y }` or `null`;
  - a transform appends parameters to it: `&w=640&fmt=webp` (and `h`, `fit`, `q`, `dpr`), or `&preset=card` with an
    optional `&w=` bucket and `&fmt=` among the preset's formats; `presets.card` in a selected stub is exactly that URL
    in the preset's first format;
  - unsigned URLs stay within `GET /api/query/v1/media/policy`: a preset, or a `w` bucket for `srcset`, with `fmt`
    avif (since M10-A), webp or jpeg (a preset's own formats) and `dpr` up to 2, never larger than the source; anything else (`h`, `fit`,
    `q`, `fp`, `png`, `dpr=3`, enlarging) is signed on the server (`sig`, keyed by `Aronia:Media:SigningKey`, which
    the front end's server is given; 10 has the algorithm);
  - `<picture>` sources are WebP and JPEG in v0; since M10-A AVIF too (`fmt=avif` within the host's AVIF budget,
    [10](10-platform.md#media)); the ThumbHash `placeholder` is v1 (`null` now).
- As built (M6-B): `@aronia-cms/client` builds the unsigned URLs (`imageUrl`, `imageSrcSet`, `srcSetWidths`, `imageSize`,
  `focalPosition`, `presetOf(schema, "card")`, `presetsOf(schema)` (every preset by name, typed: `const presets =
  presetsOf(schema)` once, then `presets.card`; an unknown name is a compile error), `shareImageOf(asset, preset?)`,
  `DEFAULT_WIDTHS`), and `@aronia-cms/react`'s `<Image asset sizes preset widths formats alt priority pictureClassName>`
  renders a `<picture>` with a WebP source and a JPEG `<img>` (a preset's own formats when
  it has fewer; since M10-A an AVIF source first, `ImageFormat` being `"avif" | "webp" | "jpeg"`, and with a preset only
  when the preset lists `avif`), `srcset`s of the width buckets up to the file's width (with a preset, up to its
  width, without those that would repeat a file), each named with the width its file has (narrower than the bucket for an `inside`
  preset whose height decides, and for an image too small for the preset), the rendered size (in a preset, that of the file the server makes by its fit,
  [10](10-platform.md#media)), the focal point as `object-position`, `alt` from the asset
  (empty when it has none), `loading="lazy"` (`priority` loads eagerly with high fetch priority) and `decoding="async"`.
  Astro's `Image.astro` takes `pictureClass` for the `<picture>`; React's `pictureClassName` does the same. `className`
  (`class` in Astro) stays on the `<img>`. SVG and other files render as a plain `<img>` of the file, with no `<picture>`
  for the class to land on. Nothing in the browser signs. Asset URLs are relative
  unless the host sets `Aronia:Media:BaseUrl`; Aspire and `aronia dev` set it to the host's URL. In production it must be an
  address the public can reach, since a share image (`og:image`) on a headless front end uses `Aronia:Media:BaseUrl`;
  without it, `og:image` is on the site's origin, and a proxy must send `/api/query/v1/assets` to the CMS (a Razor host
  serves it under `/__aronia`).
  `shareImageOf` makes the `TemplateHead.image` from an asset stub and an optional preset as `{ url, alt?, width?,
  height? } | null`: an unsigned transform in JPEG (or PNG when the preset's format is PNG), since not every reader of
  Open Graph tags takes AVIF or WebP; without a preset it asks for a width bucket (up to 1200, no larger than the file)
  and reports the size that bucket renders at; an SVG, a file the host doesn't transform, or a preset with neither JPEG
  nor PNG gives null.

### Images in a preview

*As built (M14-A)*. An asset that isn't published (just uploaded into a draft, or in a changeset) has no public URL:
the asset endpoint serves published assets only, and an `<img>` carries no token. So a read through a **preview
token** gives every asset URL it returns, the stub's `url` and a selected preset's, a grant bound to that token:

- `&preview={token id}~{expiry}~{sha256}~{focal x}~{focal y}~{mac}`, appended to the URL the stub would have anyway
  (the `v` and any preset or width parameters stay). The MAC is HMAC-SHA256 over the asset's id and the rest of the
  grant, with a key derived from `Aronia:Media:SigningKey` for this purpose only, cut to 16 bytes. The expiry is the
  token's.
- The asset endpoint, given `preview`, checks the MAC, the expiry and that the token is still a live preview token
  (revoked or expired: `not_found`, after the authenticator's 10-second cache as every token), then serves the blob the
  grant names (the asset's file as the layer had it when the URL was made) under the same transform policy, with the
  focal point the grant carries, `Cache-Control: private, no-store` and `Content-Security-Policy: sandbox`. Changing
  any part of the grant, using it for another asset, or leaving it off is `not_found`.
- Nothing changes for published reads: they carry no grant, and the plain URL of an unpublished asset stays
  `not_found`. The image helpers (`imageUrl`, `imageSrcSet`, `<Image>`) append their parameters to the stub's URL, so
  they keep the grant without knowing about it.
- The grant is a bearer capability for one file until the token ends (an hour at most by default), like the preview
  link itself; it never reaches a shared cache (`no-store`), and a preview page is `private, no-store` too.
- A published restricted asset (M20-C) gets a signature of its own on published reads (`access`, [Members-only
  content](#members-only-content)); a preview's URLs carry the preview grant instead.

## Caching and revalidation

- **SSR pages tag themselves.** The adapter installs a per-request tag collector. Every client call adds the cache
  tags of its responses, and at the end the adapter sets the page's `Cache-Tag`/`Surrogate-Key` header, or calls
  `cacheTag()` in Next.js.
- **Publishing purges exactly what changed.** A publish event lists the affected tags. The adapters'
  `handleRevalidate(request)` endpoint verifies the webhook signature and calls the platform's purge or
  revalidation. There are recipes for:
  - Vercel/Next (`revalidateTag`);
  - Netlify (cache tags purge);
  - Cloudflare (`Cache-Tag` purge);
  - Fastly (surrogate keys);
  - Nuxt/Nitro;
  - Astro on-demand rendering.
- **Static and incremental builds** use `GET /sites/{site}/routes` for the page list and `GET /feed?since=` for what
  changed since the last build.
- As built (M6-A), the contract `handleRevalidate(request)` implements: a `revalidate` webhook (created with
  `webhooks.create { kind: "revalidate", url, secret }`, or declared in configuration as
  `Aronia:Webhooks:Endpoints:{name}:{Url,Secret,Kind=revalidate}`, which is how `dotnet new aronia` and Aspire wire the
  starter's endpoint) posts one message per publish:

  ```json
  { "type": "aronia.revalidate", "timestamp": "2027-03-01T09:30:00Z",
    "data": { "tags": ["e:0195…", "r:main:en", "a:0195…"], "event": { "id": "0195…", "type": "changeset.published", "at": "…" },
              "part": 1, "parts": 1 } }
  ```

  with Standard Webhooks headers (`webhook-id`, `webhook-timestamp`, `webhook-signature: v1,<base64 HMAC-SHA256 of
  "{id}.{timestamp}.{body}" keyed by the secret's bytes after whsec_>`). The adapter checks the signature over the raw
  body and a timestamp within five minutes, answers 2xx (anything else is retried with backoff, the same `webhook-id`),
  and purges or revalidates each tag; `s:{site}` stands for the whole site, and `x:{site}` purges a response whose tags
  were collapsed over the budget (every publish that can change the site's content emits it). A publish with more than
  250 tags arrives in parts (`part`/`parts`). The tags are exactly those of 06's caching rules, so a page that
  collected `e:` and `l:` tags from its responses is purged when anything it showed changes.

- As built (M6-B): `@aronia-cms/client` has the framework-free receiving end. `verifyWebhook(headers, body, { secret })`
  checks the Standard Webhooks headers with Web Crypto (any of several `v1,` signatures, for rotated secrets; a
  five-minute window), `parseRevalidation(body)` reads the payload, and `handleRevalidate(request, { secret, purge })`
  answers 204 after `purge(tags)`, 401 for a message that fails verification (so a bad or failed purge is retried with
  the same `webhook-id`) and 405 for anything but POST. It checks the headers and the timestamp before it reads the body,
  reads at most `maxBodyBytes` (256 KiB; more is a 413), and `createRevalidateHandler` (what the adapter mounts) remembers
  the ids it purged within the window, so a replayed message is answered 204 without purging again (a failed purge isn't
  remembered, so the retry purges). `budgetTags(tags, sites, max = 200)` caps a tag list: unchanged up to the budget,
  else `s:{site}` and `x:{site}` for each site taken from the `r:`, `l:`, `s:` and `x:` tags plus `sites` (the bound
  client's site); if no site is known it keeps the first `max` tags rather than collapsing a non-empty list to nothing.
  `createTagCache({ ttlMs, maxEntries, maxBytes, maxVariantsPerPath, key, tagHeader, maxTags, site, bypass })`
  is a page cache keyed by URL and indexed by the pages' `Cache-Tag`: it keeps GET responses that are 200, tagged,
  public, set no cookie and don't `Vary: *` (the headers named in `Vary` become part of the key); a HEAD is answered from
  a kept GET without a body and never kept. It indexes the full tags a page read and stores and sends the capped header
  (`maxTags`, default 200: `s:{site}` and `x:{site}`; `site` names the bound site, a string or a function of the request,
  which the adapters pass), so a publish of one entry still purges pages precisely by their
  `e:` tags while the response header stays within CDN limits; `s:{site}` purges every page of the site (or with no
  known site) and `x:{site}` the collapsed ones. It is bounded by entries (1000) and bytes (64 MiB; a body over a quarter of
  that isn't kept), the default key is the path, without the host (made-up `Host` headers share the path's one page),
  drops tracking parameters (`utm_*`, `gclid`, `fbclid`, …) and sorts the rest, and
  at most 8 variants of a path are kept (query strings and the headers it varies on): one more takes the place of an expired
  one, else of the one with a query used longest ago, never of the address without a query. `Vary: Host` puts the URL's host
  in the key: the adapters send it on a site with a host per locale, which serves a different page at `/` on each
  host, and send pages for a host that is no origin of the site `no-store`, so made-up hosts never take a variant. On
  other sites the adapters name the page's origin (`Aronia-Origin`, `ORIGIN_HEADER`): a kept page is served on that
  host (and to a probe host, `isProbeHost`) only, so a request on an alias reaches the app and its redirect; a host that
  renders the page itself (a proxy that rewrites `Host`, a host the CMS doesn't know) is remembered for the ttl and
  shares the kept page from then on (64 such hosts at most). `purge(tags)` drops every page tagged with one of them
  (`s:{site}` the whole site; `x:{site}` is an exact tag), and a page being rendered when one of its tags is purged
  (or its site, or any `s:` tag when its site isn't known) is sent but not kept. Purges are remembered only while
  renders are under way, bounded (20 000 tags); when that is full, the renders under way are refused rather than
  keeping a possibly stale page. GETs that arrive while another renders the page at the same host and key wait for it, at most two renders and two
  seconds in all (none with `ttlMs: 0`), and
  are answered only by what the cache kept: an answer that can't be kept (not 200, untagged, `private`, `no-store`, a cookie, too large, its visitor left) is never
  another's, and releases them as soon as its headers say so. They render their own when the render fails or is slow (a later request takes a slow one's
  place), one of them takes over when its visitor leaves or a purge made it stale, and a page whose last render couldn't be kept isn't waited for.
  `HEAD` requests and bypassed ones never wait. `handle(request, render, { deadline })` stops a request's wait for another's render at a page view's deadline too. A request whose page view runs out of time gets its error answer at its own deadline, nothing is kept for it, and the next request tries again. Nothing is kept per key once a render ends (refusals are hashes in a table of fixed size). A kept page's
  `If-None-Match` is answered 200 with its body: the adapters give pages no `ETag`, and a `304` would send the policy of the kept render's scripts to
  a browser that holds another body. A cache in a shared store that an app writes itself has the same problem: record a
  ticket before reading and check it before writing, or a page written after one of its tags was purged stays until
  its ttl. A page with a [cache limit](#cache-limits) is kept for the shorter of the ttl and what its `Cache-Control` says, and a hit of it says its `Age`;
  other pages are kept for the ttl whatever their `Cache-Control` says. Its record of purges belongs in the shared store too, since the webhook reaches one process only, and the
  check and the write in one atomic step. The TanStack Start adapter
  mounts it: with a revalidate secret (`ARONIA_REVALIDATE_SECRET`) self-hosted pages are cached for an hour and purged
  on publish; without one there is no cache, since nothing would say what changed, and the adapter caps the header on
  the way out (`maxTags`, default 200). Left to its default without a secret outside development, both adapters log once
  at the first request that the page cache is off because `ARONIA_REVALIDATE_SECRET` isn't set, and that `cache: null`
  silences it; the secret is never logged. A CDN plugs in through `purge`
  (Cloudflare's, Fastly's or Netlify's purge-by-tag API with the same tags), and the pages' `s-maxage` lets it cache
  them until then. Recipes for the platforms in the list above are documentation, not code, in v0.

## Statistics

What a front end does for the optional [statistics module](10-platform.md#statistics) (the exact contract is the
[plan](../plans/statistics.md)). The same in TanStack Start, Astro and Razor:

- **In the browser**, for people. A component on the page (`<AroniaStatistics page={page} />`, `AroniaStatistics.astro`, `<SiteStatistics />`) says which entry
  and locale is shown, also after navigation in the browser, and on the not-found page that the address is missing (not on a
  gone answer, 410, which uses the same page: it isn't a missing address to fix). A search box uses
  `countSearches()` from `@aronia-cms/client/statistics`, a rendered page of results `SearchStatistics`: a search counts once it settles or a result is
  opened, and not again when somebody goes back to the results. All of it posts to `/__aronia/collect` on the site's own origin, which refuses posts from other sites.
  The Razor components ask for their script with a low priority, after the page's stylesheets and fonts.
- **On the server**, for bots. `aroniaHandler`, `aroniaMiddleware` and the Razor site's endpoints see each page's response **outside the page cache**. A page
  carries its entry and locale in an internal header, `Aronia-Entry`, that the cache keeps and the adapter removes on the way out, so a cached page
  counts too. Only a request that looks automated is looked at further.
- **To the CMS** in batches, every ten seconds or hundred events, with `ARONIA_STATISTICS_TOKEN` ([09](09-security.md#statistics)). A page never waits for
  it: a batch that fails is dropped, and counting stops for a while when the token is refused. Without a token nothing is sent. A Razor site in the CMS's
  host hands its counts over in process, with no token; one in a host of its own sends them with `Aronia:Statistics:Forward:Url` and `:Token`.
- **Left out**: previews, prefetches and prerendering, known bots among the browser's counts, pages refused with 401 or 403,
  redirects and gone answers (410).

A site behind a CDN that caches pages still counts people, not the bots the CDN answers. A site with no server at all can't collect.

## Structured data

Every page gets its schema.org structured data as JSON-LD: one graph in one script in the head, written by `seoHead` from
what the Query API returned. A front end adds what only it knows, beside the template it is true of. The content model
says nothing about schema.org and editors never see it: a mapping kept in the CMS drifts from what the page shows, which is
what search engines check it against, and which types they use changes faster than a content model should.

| Node | `@id` | From |
|---|---|---|
| The site's `organization` option, when given | its own, else `{origin}/#organization` | the front end |
| `WebSite` | `{origin}/#website` | the origin; `siteName`; the organization as `publisher` |
| `WebPage` | the page's canonical URL | the head's title and description, the locale, `firstPublishedAt` and `publishedAt` |
| `BreadcrumbList`, when the page has ancestors | `{url}#breadcrumbs` | `breadcrumbs`, then the page itself; one without a URL or title is left out |
| The template's own | its own, else `{url}#{type}` in lower case, then `-2`, … | the template's `jsonLd` |

```ts
ArticlePage.jsonLd = (entry: Article, { absolute, ids }: JsonLdContext): JsonLdInput => ({
  "@type": "Article",
  headline: entry.fields.heading,
  datePublished: entry.fields.publishedOn,
  author: { "@type": "Person", name: entry.fields.author?.sys.title },
  image: absolute(entry.fields.hero?.url),
  publisher: { "@id": ids.organization },
});

// The route's head: pageHead passes the template's jsonLd on.
seoHead(page, { ...pageHead(templates, page), site, siteName: "Example", organization: { "@type": "Organization", name: "Example AS" } });
```

- A template returns one node, a list or nothing. **The first is what the page is about**: it gets `mainEntityOfPage`
  unless it has one. A node with the `@id` of another is merged into it, its properties winning: `{ "@type":
  "ContactPage", "@id": ids.page }` makes the page a contact page.
- **Empty values are left out** at any depth (null, an empty text or list, an object with nothing but its `@type`), so optional
  fields need no conditions.
- **Only what the page shows** belongs in it. Dates a reader sees come from the content's own field, not from `sys`.
- Values are typed loosely. `schema-dts` (types only) works with it: `… satisfies Article`.
- No graph without an absolute URL (the site has no origin here and there is no `baseUrl`); `jsonLd: false` turns it off.
  A `noindex` page has one all the same, so it can be checked in development.
- It carries no stega marks, and nothing in a value can end its script: `jsonLdText` escapes `<`, `>`, `&` and the line
  separators for Astro's `SeoHead`, and TanStack Router writes its own `script:ld+json`.

`jsonLd(page, options)` and `jsonLdText(graph)` are in `@aronia-cms/client`, for any front end. What the graph is, case by
case, is in `tests/fixtures/jsonld/cases.json`, which `jsonld.test.ts` runs and so does the [Razor front
end](#the-razor-front-end-m19) (`JsonLdGraph`, M19-B).

## SEO and i18n helpers

The framework-free packages include (as built in `@aronia-cms/client`, M5-A: `sitemap`, `alternateLinks`, `canonicalUrl`
and `localeFromPath`; since the site origins, `robots`, `siteOrigin` and the `site` option; see [the client](#the-client-and-the-typed-query-builder)):

- `sitemap()` from `routes`, with `hreflang` alternates and `lastModified`;
- `alternateLinks(entry)`;
- `canonical(entry)`;
- `robots(site)`: `Disallow: /` when the site isn't indexable, else `Allow: /` and the sitemap's absolute URL;
- locale detection from the route under the site's URL strategy (`localeFromPath`), and from the request's host on a
  site with a host per locale (`localeFromHost`);
- `routesByLocale(routes)` and `sitemap(routes, { site, locale })`: one sitemap per origin on a site with a host per
  locale, its `xhtml:link` alternates on the other locales' origins, and `robots(site, { locale })` for each host;
- `redirectLocation(redirect, { site, locale })`: a redirect's path in another locale made absolute on that locale's
  origin.

Absolute URLs come from the site's **origin** (`cms.site()`, [06](06-api.md#sites)), which the host's configuration
gives per environment ([ADR 0029](../adr/0029-site-host-names-in-configuration.md)): the same front end build writes
`https://www.example.com/…` in production and staging's own address in staging, and a staging copy, not indexable by
default, asks search engines to stay away. The adapters' `loadPage` (TanStack Start) and `resolvePage` (Astro) read the
site beside the page (`site`, null when it can't be read) and `seoHead(page, { site })` uses it; the starters pass it.
`cms.site()` keeps its answer a minute, and when a refresh fails for a reason that passes (the host unreachable or
timing out, a 5xx, a 429) it keeps using the last answer for up to a day (`SITE_STALE_MS`; never for another 4xx, such as
a site no longer served): sites change only when the host restarts, so a blip neither renders pages `noindex` nor leaves
a site with a host per locale without its locales. When `cms.sites()` has been read within the minute and its answer holds
the site, `cms.site()` is answered from it, so a front end serving several sites reads one request for both. That
includes another public site a token for one site sees in the list, though `GET /sites/{site}` with that token answers
403. A page rendered with no site at all (the first read failed) is
`noindex` and sent `Cache-Control: no-store`, so the page cache and a CDN never keep it past the blip.

### The canonical URL of a paged list

A page's canonical URL is its path without a query, which is right for a query that doesn't change what the page is (a
campaign's parameters). The older pages of a paged list aren't copies of the first, so each gives its own: `Canonical` on
`PageHead` in Razor, `canonical` in both adapters' `seoHead` (and in `canonicalUrl` and `jsonLd`). Name only the parameters
that make the page what it is, never the request's whole query.

```razor example=StoryPages.razor
@inherits SiteComponent
@* Ten stories a page, at ?after=… for the pages after the first: each is a page of its own to search engines. *@
<PageHead Canonical="@(string.IsNullOrEmpty(After) ? null : $"?after={Uri.EscapeDataString(After)}")" />
<ul>
    @foreach (var story in _stories?.Items ?? [])
    {
        <li><a href="@UrlOf(story)">@story.Entry.Heading</a></li>
    }
</ul>
@if (_stories?.Next is { } next)
{
    <a rel="next" href="?after=@Uri.EscapeDataString(next)">Older stories</a>
}

@code {
    private EntryPage<Story>? _stories;

    private string? After => Request.HttpContext.Request.Query["after"];

    protected override async Task OnInitializedAsync() =>
        _stories = await Site.Query<Story>().OrderBy(s => s.Rank).After(After).Take(10).ToPageAsync();
}
```

```tsx
// TanStack Start: the route has validateSearch and loaderDeps for `after`.
head: ({ loaderData, match }) => {
  if (!loaderData) return {};
  const { after } = match.search;
  return seoHead(loaderData.page, { site: loaderData.site, canonical: after && `?after=${encodeURIComponent(after)}` });
},
```

```astro
---
const after = Astro.url.searchParams.get("after");
const head = seoHead(page, { site, canonical: after && `?after=${encodeURIComponent(after)}` });
---
```

| Value | Canonical URL |
|---|---|
| null or empty | the page's own, as before |
| `?after=x` | the page's own with the query after it (in a Razor page endpoint, the endpoint's) |
| `/news?after=x`, `news?after=x` | the path on the origin the page's own is on |
| `https://docs.example.org/news` | as it is (`http` and `https` only) |
| `//docs.example.org/news` | a path like any other, `/docs.example.org/news`: the request's path can start with two slashes, and must not name another host |
| anything with a `#fragment` | without it; a fragment alone is empty |

- **Nothing is escaped or decoded**, as in the page's own URL, so escape what goes into the query
  (`Uri.EscapeDataString`, `encodeURIComponent`). Stega marks, tabs and line breaks are removed.
- It wins over the route's own canonical (a page served from its fallback locale's content). A query alone goes after that
  one, on its origin, so prefer it to a whole path. The content model has no canonical field of its own; a template that
  reads one from a field passes it here.
- The structured data follows it: the page's `url` and `@id`, the last breadcrumb, and `url` in the template's `jsonLd`.
  The site's and the organization's ids stay on the site's origin. `og:url` is the front end's own tag: write it from
  `Request.CanonicalUrl` inside `PageHead` in Razor, where it is the URL given, or from `head.canonical` in Astro.
- `hreflang` alternates stay the pages without a query: a cursor of one locale's list means nothing in another's.
- A page of a Razor app's own has no URL of its own in the CMS, so a query alone gives it no canonical URL and a whole
  path does.

The rule is in `tests/fixtures/seo/cases.json` (`given`) and, for the structured data, `tests/fixtures/jsonld/cases.json`.

**Aliases** on a site whose paths name the locale (or that has one) redirect in the adapters too: a request on a host
that isn't the site's origin (outside preview, not a probe host) is resolved by its full URL first (`resolve?url=`), and
a redirect to the site's origin (an alias's 308) is answered; on any other host (one the CMS doesn't know, a proxy that
rewrote `Host`, another site's) the path is served as on the origin, as before (its canonical URL names the origin), and
the host isn't asked about again for a minute. The rule is `resolveOfRequest` in `@aronia-cms/preview`.

**A host per locale** (`urlStrategy: "hostPerLocale"`, [03](03-content-model.md#sites)): paths name no locale, so the
adapters read the site first (`cms.site()`, kept a minute) and pass `resolve` the locale whose origin the request's
host is (`localeFromHost` over `origins`). A host that is no locale's origin is resolved by its full URL
(`resolve?url=`): an alias redirects to its locale's origin; a host the CMS doesn't know (`not_found` with `host`) is
a 404 on an indexable site, and on one that isn't (a local dev server, staging) the default locale's page. A
**health check** on an IP address or `localhost` (`isProbeHost`: a Kubernetes probe on the pod's IP, a load balancer's
check) gets the default locale's page on an indexable site too. A page for a host that is no origin of the site comes
back with `offOrigin`: the adapters hand `seoHead` the site as not indexable (so it is `noindex`) and send it
`Cache-Control: no-store`, so neither the page cache nor a CDN keeps it. A redirect to another locale's path goes to that locale's origin
(`redirectLocation`). The rule is `resolveOfRequest` in `@aronia-cms/preview`, which both adapters call. The SEO helpers put
every URL on its locale's origin: `alternateLinks` and `canonicalUrl` (with `route.canonicalLocale`) cross hosts, and
each host serves its own `sitemap(routes, { site, locale })` and `robots(site, { locale })`. A front end of its own
does the same: `cms.resolve(path, { locale })` with the locale of the request's host, `cms.resolveUrl(url)` otherwise.
The adapters' helpers for it are `resolveOfRequest`, `localeOfRequest` and `redirectOfRequest` in `@aronia-cms/preview`.
**Deployment:** the front end must see the browser's `Host`. A proxy in front of it keeps the original host
(nginx's `proxy_set_header Host $host;`, Caddy and most platforms do by default), or redirects aliases to their
origins itself before the front end; a proxy that sends its upstream's name makes every request an unknown host.
A reference, a link, a breadcrumb or an entry names the locale its URL is in (`sys.locale` on a stub, a breadcrumb and
an entry, `locale` on an internal link, [06](06-api.md#entries-components-and-references-on-the-wire)). References and
breadcrumbs resolve in the reading chain ([03](03-content-model.md#invariant-part-and-variants)), so their URLs are the reading locale's wherever it has a route (a
page live in another locale only is served on the reading locale's host at its fallback route, and an entry served
that way has its own URL among `sys.alternates`, which `alternateLinks` and `canonicalUrl` use); a target with no
route there has its own locale's URL. `urlOf(target, { site, locale })` (`@aronia-cms/client`) makes such a URL
absolute when it is in another locale than the page (for an entry, `sys.locale`, else its `locale`), and rich text does
the same with `links: { locale, origins }` (`toHtml`'s option, the React `RichText`'s and Astro `RichText.astro`'s `links`
prop). The adapters send `Vary: Host` with every page of such a site, which puts the host in the tag cache's key,
since `/` is a different page on each. Most CDNs (Cloudflare, Fastly, CloudFront, Varnish) key on the host already;
some (Akamai by default) don't cache a response that varies on anything but `Accept-Encoding`, so configure them to
ignore `Vary: Host` there. A site whose front end can't read the site gets
`missingLocale` from every resolve: nothing names the locale. In the admin's pane, which frames one origin, the link
names the locale (below).
