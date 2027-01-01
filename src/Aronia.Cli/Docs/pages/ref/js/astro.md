# Astro package

Integration, middleware options, templates, components, and content layer loader for @aronia-cms/astro.

> **At a glance**
>
> `@aronia-cms/astro` connects Astro sites to Aronia with request middleware, page resolution, typed templates, components, and a static content loader.
>
> - Mount the middleware with `aroniaMiddleware(cms)`. Key options include `forms`, `cache`, `revalidateSecret`, `visitor`, `statistics`, and `deadlineMs` ([`aroniaMiddleware` options](/docs/ref/js/astro#aroniamiddleware-options)).
> - The `astro.config.mjs` integration is optional, adding `contentSecurity` headers and a startup check for `ARONIA_URL` ([The integration](/docs/ref/js/astro#the-integration)).
> - The default page cache turns on outside development only when a revalidate secret is set. Pass `cache: null` when a CDN caches pages ([Development and page cache](/docs/ref/js/astro#development-and-page-cache)).
> - Resolve pages in `src/pages/[...path].astro` with `resolvePage`, and load shared menus or settings with a page shell ([Pages and templates](/docs/ref/js/astro#pages-and-templates), [Page shell](/docs/ref/js/astro#page-shell)).
> - Static builds use `aroniaLoader` from `@aronia-cms/astro/loader` ([Content layer loader](/docs/ref/js/astro#content-layer-loader)). Follow [Render a site with Astro](/docs/how-to/astro-front-end) for setup steps.

## `@aronia-cms/astro`

The Astro package provides the integration, middleware, page resolution, templates, components, and a content layer loader for an Astro site. For setup steps, see [Render a site with Astro](/docs/how-to/astro-front-end). For how the pieces fit together, see [Headless front ends](/docs/topics/headless). See also [JavaScript packages](/docs/ref/js), [TanStack Start package](/docs/ref/js/tanstack-start), [Caching](/docs/topics/caching), and [Cache headers and tags](/docs/ref/cache-headers).

```sh
npm install @aronia-cms/astro @aronia-cms/client
```

```ts
// src/middleware.ts
import { aroniaMiddleware } from "@aronia-cms/astro";
import { cms } from "./cms";

export const onRequest = aroniaMiddleware(cms);
```

### The integration

```js
// astro.config.mjs
import { defineConfig } from "astro/config";
import { aronia } from "@aronia-cms/astro/integration";

export default defineConfig({
  output: "server",
  integrations: [aronia({ contentSecurity: { scripts: ["https://plausible.io"], connect: ["https://plausible.io"] } })],
});
```

The `aronia()` argument is an `AroniaIntegrationOptions`.

| Option | Default | What it does |
| --- | --- | --- |
| `contentSecurity` | none | Allowed external sources sent as `Content-Security-Policy`. Astro sends no policy under its development server, so test changes in a production build. See [`contentSecurity`](/docs/ref/js/tanstack-start#contentsecurity). |
| `requireUrl` | `true` | Whether the built server refuses to start without `ARONIA_URL`. Set `false` if your client gets its address another way. |

The integration is optional. Without it, pages still get the [three basic headers](/docs/how-to/cms-hostname#the-site-s-own-headers) from the middleware, but no Content-Security-Policy, and a missing address surfaces on the first request rather than at startup. A build that prerenders even one page needs `ARONIA_URL` while building.

### `aroniaMiddleware` options

```ts
function aroniaMiddleware<S extends SchemaShape>(cms: AroniaClient<S>, options?: AroniaMiddlewareOptions): MiddlewareHandler;
```

The middleware handles the preview routes and the revalidate endpoint. For every other on-demand request, it puts the client (bound to the request's preview token and a tag collector) in `Astro.locals.aronia`, and sets `Cache-Tag` and `Cache-Control` from what the page read. A prerendered page gets the client only, and it reads as a signed-out visitor.

`Astro.locals.aronia.cacheAtMost(seconds, by?)` [shortens how long the page is cached](/docs/how-to/cdn#shorten-one-page-s-lifetime). `by` names the caller in the development header. Without it, the calling file is named.

| Option | Default | What it does |
| --- | --- | --- |
| `baseUrl` | The client's `baseUrl` | The host's base URL, for the preview check and stream. |
| `forms` | none | Mounts `POST /__aronia/form` for [forms](/docs/how-to/contact-form#5-draw-the-form). `{}` uses the defaults. See [Forms middleware options](/docs/ref/js/astro#forms-middleware-options). Without it, the site has no forms endpoint. |
| `frameAncestors` | `[]` | Origins allowed to embed the site in a frame alongside the site itself, such as `["https://partner.example.com"]`. See [the site's own headers](/docs/how-to/cms-hostname#the-site-s-own-headers). |
| `site` | none | Site ID to read in an app serving several sites. Without it, uses the client's site or [the request's site](/docs/ref/js/client#which-site-a-request-is-for) (the preview token's site, else the hostname's). Prerendered pages read this site, else the client's own. |
| `revalidateSecret` | `ARONIA_REVALIDATE_SECRET` | The revalidation webhook's secret (`whsec_...`). Without one, the revalidate endpoint returns `404`. |
| `cache` | An in-memory `createTagCache()` when a revalidate secret is set, outside development | The page cache. Pass `null` to disable it for a CDN. A cache you pass is used in development too. The default cache receives `tagHeader`, `maxTags`, and the request's resolved site, indexes full tags, and stores and sends the capped header. |
| `purge` | none | Additional purge callback run after the page cache, such as a CDN purge-by-tag API. |
| `previewPath` | `/__aronia/preview` | Where the preview routes are mounted. |
| `revalidatePath` | `/__aronia/revalidate` | Where the revalidate endpoint is mounted. |
| `publicOrigins` | none | The site's own public origins (`https://www.example.com`), for a server behind a proxy whose request URL is an internal address. The preview entry and `POST /__aronia/form` accept these origins in their same-origin checks; `X-Forwarded-Host` is never trusted. |
| `secureCookie` | `true` | Marks the preview cookie `Secure`. |
| `tagHeader` | `Cache-Tag` | Response header carrying the page's cache tags. The default page cache reads, caps, and writes this header too. |
| `maxTags` | `200` | Maximum tags a page's `tagHeader` carries before collapsing to `s:{site}` and `x:{site}` for each site named by its tags or the request's resolved site. Applies with or without the page cache on the way out. |
| `cacheControl` | `public, max-age=0, s-maxage=31536000, stale-while-revalidate=60` | `Cache-Control` for published pages, redirects, `404`s, and `410`s. Other statuses get `no-store`, preview responses get `private, no-store`, and signed-in visitors get `private, max-age=0`. A `private` or `no-store` set by the page itself wins. |
| `stream` | `false` | Streams HTML as Astro renders it. By default a page is read whole first, so reads made by components rendered after its frontmatter tag it too, and stega marks are removed from its head and attributes. |
| `stega` | `true` | Requests stega marks in the admin preview. Set `false` for a front end that cannot take marked strings. |
| `statistics` | `true` | Handles `/__aronia/collect` for [statistics](/docs/how-to/statistics) components, counts bot fetches, and forwards batches to the CMS using `ARONIA_STATISTICS_TOKEN`. Without the token, nothing is sent. Set `false` to omit the endpoint. |
| `visitor` | none | Callback `(context) => Visitor | null | undefined` returning the signed-in visitor's groups from the app's own sign-in. Their requests skip the page cache and are `private`. Without it, every request reads as a signed-out visitor. |
| `deadlineMs` | `10000` | Maximum total time in milliseconds for all reads in a request (including retries and error-page reads). Exceeding it throws `DeadlineError` and renders `500.astro` with `no-store` and security headers. Pass `0` to disable, or call `Astro.locals.aronia.client.withDeadline(null)` per endpoint. Prerendered pages, preview routes, statistics, and change feeds are exempt. |
| `fetch` | The global `fetch` | A `fetch` implementation for the preview check and stream. |

The `visitor` hook always runs on Astro requests, even when a preview cookie is present. Responses with a preview cookie are never public (`private, no-store` for valid previews, at least `private, max-age=0` otherwise). If `visitor` throws, Astro renders `500.astro` with `no-store` and security headers rather than a cached public page.

#### Development and page cache

Development means Vite's `import.meta.env.DEV` or `NODE_ENV=development`. Vitest sets `import.meta.env.DEV`, so tests get no default page cache. Outside development, leaving `cache` at its default without a revalidation secret logs one warning on the first request naming `ARONIA_REVALIDATE_SECRET` and `cache: null` (the secret is never logged). Pass `cache: null` when a CDN or proxy caches pages, which also silences the warning. See [Caching](/docs/topics/caching) and [Cache headers and tags](/docs/ref/cache-headers) for how the page cache, cache limits, and tag budgeting work.

#### Forms middleware options

`aroniaMiddleware(cms, { forms: { ... } })` accepts:

| Option | Default | What it does |
| --- | --- | --- |
| `site` | Middleware's `site`, else `main` (preview's site in preview) | Target site key, or `(request, previewToken) => string | Promise<string>`. |
| `token` | `ARONIA_FORMS_TOKEN` | Service token with the `forms:submit` scope, or a function returning it. |
| `timeoutMs` | `10000` | Maximum wait time for the CMS in milliseconds (also the upper limit). |
| `messages` | Built-in English and Norwegian | Additional localized visitor messages, or a function of the locale. |
| `path` | `/__aronia/form` | Route path for the forms endpoint. |

The visitor IP comes from Astro's `clientAddress` (sent in `Aronia-Visitor-Address` for rate limiting and spam checks only, never from a raw request header), and visitor groups come from the middleware's `visitor` hook. The CMS URL comes from the middleware's `baseUrl` or the client's `baseUrl` (`ARONIA_URL` in the starter).

#### Request locals

Declare the locals in `src/env.d.ts`:

```ts
declare namespace App {
  interface Locals {
    aronia: import("@aronia-cms/astro").AroniaLocals<import("./aronia.gen").Schema>;
  }
}
```

`AroniaLocals` holds `client` (bound to the request's site with `forSite`), `preview` (the session or `null`), `tags`, `page` (the page being rendered, or `null`), `gone` (whether the path is gone for good, `410`), and `url` (the public URL resolved by the middleware). When the app serves several sites and the site was picked per request, the response gets `Vary: Host`. If the request's host matches no site, `client` remains unbound and `unknownHost` is set, causing `resolvePage` to return `404` with `no-store`. `aroniaOf(Astro.locals)` returns these locals, or throws a `TypeError` naming the missing middleware. `pageOf(Astro.locals)` returns the current page or `null`.

#### Public URL and Host resolution

The middleware resolves the request's public URL once per request, after the revalidate endpoint. It uses that URL for preview routes, site selection, page cache keys, and `resolvePage`. It wraps `GET` and `HEAD` requests with the resolved URL. Other methods keep their original request body and expose the URL in `Astro.locals.aronia.url`. An unknown hostname on an indexable site returns `404` with `Cache-Control: no-store`.

When `security.allowedDomains` matches `Host`, the middleware keeps Astro's validated URL. When it does not, Astro's Node adapter falls back to a probe host (`localhost` or an IP address):

- A `Host` header that is not a probe host is combined with Astro's scheme. A `Host` header matching Astro's URL needs no origin lookup.
- A probe `Host` (such as `docs.localhost:3000` or `localhost:<port>`) is used only when its host and port match a configured origin of a served site, including any locale origin. Ports are compared exactly, and an origin without an explicit port uses its scheme's default (`80` or `443`, from the origin's scheme rather than Astro's behind a TLS proxy).
- A probe `Host` that matches no configured origin keeps Astro's URL and serves the first site.

See [Render a site with Astro](/docs/how-to/astro-front-end) for proxy and `ARONIA_ALLOWED_HOSTS` setup, and [Headless front ends](/docs/topics/headless#astro) for how the site is chosen.

#### Origin caching and allowed hosts

Configured origins are cached for 1 minute. If reading origins fails, the middleware keeps Astro's URL, sends `Cache-Control: no-store`, and skips the page cache. See [Render a site with Astro](/docs/how-to/astro-front-end) for `security.allowedDomains` and proxy configuration. See [Caching](/docs/topics/caching) and [Cache headers and tags](/docs/ref/cache-headers) for origin and page caches.

### Pages and templates

`resolvePage(Astro, { path, select, shell })` resolves the request's path through the request's client for the catch-all page `src/pages/[...path].astro`:

```astro
---
import { pageHead, resolvePage, seoHead } from "@aronia-cms/astro";
import PageTemplate from "@aronia-cms/astro/PageTemplate.astro";
import SeoHead from "@aronia-cms/astro/SeoHead.astro";
import type { Schema } from "../aronia.gen";
import { templates } from "../templates";

const result = await resolvePage(Astro);
if (result.kind !== "page") return result.response;
const { page, preview, site } = result;
const head = seoHead(page, { ...pageHead<Schema>(templates, page), site, noIndex: preview !== null });
---
<html>
  <head><SeoHead head={head} /></head>
  <body><PageTemplate templates={templates} page={page} /></body>
</html>
```

It returns `{ kind: "page", page, preview, site, client }`, or a non-page result with a `response` to return (`redirect` with redirect status and `Location`, `notFound` with an empty `404` or `410`, or `restricted` with a `RestrictedError` and status `401` or `403`). On a page, `resolvePage` sets `Astro.locals.aronia.page`. Redirect, `404`, `410`, and restricted responses leave it `null`. `site` is `cms.site()`, or `null` when it could not be read.

#### Handling 404 and 410 responses

Astro renders `404` with `src/pages/404.astro` in a second pass. The middleware carries the first pass's cache tags, its `resolvePage` response headers, and any `private` or `no-store` `Cache-Control` into that pass, so the 404 page's `Cache-Tag` holds the tags of everything read in both passes. A `404.astro` that fails is logged and answered with a short plain `404` and `Cache-Control: no-store`, without cache tags.

When `src/pages/404.astro` is prerendered, Astro serves it itself, without cache tags, and with `Cache-Control` only in preview, for a signed-in visitor, or for a host that belongs to no site. The middleware rewrites `410` to that same page with status `410`. If `src/pages/404.astro` is prerendered, Astro does not allow rewriting an on-demand route to it, so a gone path returns a short plain HTML `410` response with its cache headers and tags intact and no error logged.

A page that fails renders `src/pages/500.astro` with status `500`, `Cache-Control: no-store`, and security headers. Keep that page and its layout free of CMS reads (reading from the CMS may be what failed) and render it on demand rather than prerendered. The Astro starter includes one. With the page view's `deadlineMs`, error-page reads get only what is left of the limit, never a new wait.

#### Template and head helpers

- `defineTemplates<Schema>()({ article: { component: ArticlePage, head, jsonLd, componentJsonLd } })` declares the registry. A page type without a template is a type error unless the registry has a `fallback`. With the page's `select` as a second type argument, each template's entry is typed as that select returns it. `head` returns `{ title?, description?, noIndex?, canonical?, image?, type?, shareTitle? }`; `jsonLd(entry, context)` adds what the page is about, and `componentJsonLd(entry, context)` adds its component views' nodes after it.
- `templateFor(templates, type)` returns a page type's template.
- `pageHead(templates, page)` returns the template's title, description, `noIndex`, `canonical`, `image`, `type`, `shareTitle`, `jsonLd`, and `componentJsonLd`, without stega marks. `noIndex` is additive, so a page in preview and a non-indexable site stay `noindex`.
- `seoHead(page, { title, description, baseUrl, site, canonical, xDefault, noIndex, image, defaultImage, type, shareTitle, siteName, organization, jsonLd, componentJsonLd })` returns the head for `SeoHead.astro`. `canonical` replaces the page URL; a page is `noindex` when `noIndex` is set, or `site` is not indexable or `null`. It writes `og:title`, `og:description`, `og:type` (default `website`), `og:url`, and `og:site_name`, then, with an origin, `og:image` (page image or `defaultImage`, absolute on that origin), `og:image:alt`, `og:image:width`, `og:image:height`, and `twitter:card: summary_large_image`. `shareTitle` overrides `og:title`; empty values omitted and text is cleaned of stega marks. `componentJsonLd`'s nodes follow the template's and never get `mainEntityOfPage`. `jsonLd: false` omits structured data.
- `editableFor(preview)` returns `editable(entry, "heading")` and `editable.component(...)` bound to the request.

#### Page shell

`defineShell<Schema>()` declares the queries shared across pages, such as menus and settings. They need only the site and locale, which the request's address already gives, so `resolvePage` can start their batch beside `resolve` instead of waiting for the layout.

```ts
// src/shell.ts
import { defineShell } from "@aronia-cms/astro";
import type { Schema } from "./aronia.gen";

export const shell = defineShell<Schema>()(({ q, site, locale }) => ({
  main: q.singleton("menu", { key: "main", locale }),
  footer: q.singleton("menu", { key: "footer", locale }),
}));
```

Pass `shell` to `resolvePage(Astro, { select, shell })`. In the layout, `readShell(Astro, shell)` returns the shell's results, typed by each query's name:

```astro
---
// src/layouts/Layout.astro
import { readShell } from "@aronia-cms/astro";
import { isAroniaError, isProblem } from "@aronia-cms/client";
import { shell } from "../shell";

// In an app serving several sites, catch not_found: a host no site has reaches its 404 page
// with readShell throwing the request's unknownHost.
const answer = await readShell(Astro, shell).catch((error: unknown) => {
  if (isAroniaError(error, "not_found")) return null;
  throw error;
});
const main = answer?.main;
const items = main === undefined || isProblem(main) ? [] : main.fields.items;
---
```

- `readShell(Astro, shell)` starts the batch itself when `resolvePage` was not given `shell`. Keep `shell` in a module so both the page and the layout use the same object.
- One batch serves every `readShell(Astro, shell)` call for a request and shell. The 404 page's second pass has the same request, so the 404 page makes one batch. A 410 page's 404 makes another. Only when the layout reads the shell do its tags enter the page's collector, so a redirect that returns before the layout is not tagged by it.
- The shell's locale is the page's `route.locale`, so a page served from a fallback locale gets the menu for the address's locale. If a started batch used another locale (such as after a percent-encoded prefix), `readShell` reads it again in the right one.
- Each result is that query's result or a `BatchProblem`. Test it with `isProblem`, or call `unwrap` to throw it. A query left out as `undefined` gives `undefined`, and a shell with no queries makes no request. If the whole batch fails, `readShell` rejects and still adds the failed response's tags to the page.
- In an app serving several sites, a host that matches none gets its 404 from `resolvePage` with `Astro.locals.aronia.unknownHost` set. `readShell` throws that error, so catch `not_found` as in the layout example to render the 404 page.
- Preview tokens, visitor groups, and stega marks come from the request's client, so the batch sends the same headers as `resolve`.

### Components

| Component | Props |
| --- | --- |
| `ComponentList.astro` | `items`, `of`, `field`, `components`, `props`. Works like React's `ComponentList`, with Astro components as views. `ComponentViews<C, P>` types views that declare extra props `P`. `props` is an object or a function of the item, spread after `fields`, `componentKey`, and `edit`. |
| `ComponentItem.astro` | `value`, `of`, `field`, `components`, `props`. Works like `ComponentList.astro` for a field holding one component. |
| `RichText.astro` | `value`, `components` (Astro components per type receiving `fields`, `componentKey`, `edit`, and `node`, typed with `RichTextComponents<C>`, with missing types omitted with a warning), `nodes` (top-level block overrides receiving `node` and `html`), `class`, `links`, `of`, and `field`. |
| `Image.astro` | `asset`, `sizes`, `preset`, `widths`, `formats`, `alt`, `priority`, `loading`, `class`, `pictureClass`, `data-aronia`. `class` goes on `<img>`, and `pictureClass` goes on `<picture>`. SVGs and other untransformable files render as a plain `<img>` with no `<picture>`. |
| `FieldHint.astro` | `of`, `field`. Works like React's `FieldHint`, rendering only in preview when the read has a hint for the field. |
| `PageTemplate.astro` | `templates`, `page`. Also sets `Astro.locals.aronia.page` from `page`, so a prerendered page built by the content loader has the page for its component views. |
| `SeoHead.astro` | `head`, from `seoHead`. Place in `<head>`. |
| `AroniaStatistics.astro` | `missing`. Records a view for the page resolved by `resolvePage`, or a 404 when `missing` is set in `404.astro` (not for a gone path, status `410`). See [Turn on statistics](/docs/how-to/statistics). |
| `SearchStatistics.astro` | `term`, `locale`, `results`. Wraps search results (with `data-aronia-entry={id}` on each item) to record the search and any clicked result. |
| `AroniaPreview.astro` | `session`, `streamUrl`, `exitUrl`. In preview, mounts the badge, overlay, and bridge that reloads the page when a draft changes. Renders nothing outside preview. |

For a loop written in the template, `viewOf(components, component, of, field, key, active, extra?)` from `@aronia-cms/astro` returns `{ Component, props }` for one component, with `fields`, `componentKey`, `edit`, then `extra`. `ComponentViews<C, P>` works the same as in React. A view may declare extra props on its props type, `P` may be a named interface, and `P` is inferred from `props`, not from `components`. The keys `fields`, `componentKey`, and `edit` are reserved and rejected in `props` at the type level, in both an object and a function's result.

`defineComponentView(view, jsonLd)` gives an Astro component view its `jsonLd(fields, context, component)`, and `componentJsonLd(items, components, context)` collects the nodes of a component's or a list's views in render order for the template's `componentJsonLd`. `defineRichTextComponentView(view, jsonLd)` and `richTextComponentJsonLd(value, components, context)` do the same for components embedded in rich text. Nested views are collected by their parent's `jsonLd` after its own node. The order and main-entity rules are in [JavaScript packages](/docs/ref/js/client#aronia-cms-react).

An Astro component view can call `pageOf(Astro.locals)` to read the current page (`entry`, `route`, `breadcrumbs`) without passing a prop. `resolvePage` sets it on demand, and `PageTemplate.astro` sets it for prerendered pages. It returns `null` on redirects, 404 responses, or pages where the middleware did not run.

In preview, text fields on the entry carry stega marks like any other value. `id`, `type`, and `locale` are safe to compare directly, while text needs `stegaClean`. Pass needed values as props to components that hydrate in the browser.

The package also re-exports `createTagCache`, `pictureOf`, `viewOf`, `pageOf`, `RestrictedError`, `isRestrictedError`, `stegaClean`, `stegaSplit`, `stegaDecode`, and `stegaEncode`, and from `@aronia-cms/forms/server`: `bypassesPageCacheForForm`, `currentFormPost`, and `formStateOf`, with the types `FormContext`, `FormPost`, and `FormState` from `@aronia-cms/forms`. It also exports `richTextSegments`, the function `RichText.astro` is built from, and the types `PageResult`, `ResolvedPage`, `PageContext`, `AroniaHead`, `AroniaHeadImage`, `RichTextSegment`, `RichTextNodes`, `RichTextComponent`, `RichTextComponentJsonLd`, `RichTextComponentProps`, `RichTextComponents`, `TagCache`, `PreviewSession`, `StegaSegment`, `Edit`, `Template`, `Templates`, `TemplateProps`, `TemplateHead`, `PageHead`, `AroniaMiddlewareOptions`, `FormsMiddlewareOptions`, `Visitor`, `Editable`, `ComponentView`, `ComponentJsonLd`, `ComponentJsonLdRegistry`, `ComponentViewProps`, `ComponentViewExtras`, `ComponentViews`, `AroniaLocals`, `Shell`, `ShellContext`, and `ShellQueries`.

### Content layer loader

`aroniaLoader({ client, site, types, locale, concurrency })` from `@aronia-cms/astro/loader` loads a static build's pages into a content collection. It also exports `pageKey(id, locale)` and the types `AroniaPage` and `AroniaLoaderOptions`. Each entry is `{ path, locale, id, type, page }`, keyed by `pageKey(id, locale)`, and reads as a signed-out visitor.

The first build requests `since=latest` from the change feed to get a starting cursor, then reads every route and resolves each page, `concurrency` at a time (default 8). Against an older host that does not support `latest`, the loader falls back to draining the feed from the start. Later builds read only the change feed since the last cursor.

```ts
// src/content.config.ts
import { defineCollection } from "astro:content";
import { aroniaLoader } from "@aronia-cms/astro/loader";
import { cms } from "./cms";

export const collections = { pages: defineCollection({ loader: aroniaLoader({ client: cms }) }) };
```

Source: https://getaronia.com/docs/ref/js/astro
