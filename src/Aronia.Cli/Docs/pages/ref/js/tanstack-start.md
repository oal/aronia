# TanStack Start package

Server handler options, server functions, error handling, and components for @aronia-cms/tanstack-start.

> **At a glance**
>
> `@aronia-cms/tanstack-start` exports browser-safe components and hooks alongside the server entry that mounts preview, revalidation, forms, and the page cache.
>
> - Wrap the app's fetch handler with `aroniaHandler(options)` to mount preview routes, the revalidate endpoint, and the page cache ([`aroniaHandler` options](/docs/ref/js/tanstack-start#aroniahandler-options)).
> - Forms require `forms.visitorAddress(request)` and a `forms:submit` token via `forms.token` or `ARONIA_FORMS_TOKEN` ([Forms handler options](/docs/ref/js/tanstack-start#forms-handler-options)).
> - Configure `contentSecurity` to allow extra scripts, styles, images, media, fonts, connect targets, frames, or forms, and pass the router its nonce with `routerNonce()` ([`contentSecurity`](/docs/ref/js/tanstack-start#contentsecurity)).
> - Resolve pages with `loadPage`, run extra reads in `withRequest`, and cap a page's cache lifetime with `cacheAtMost` ([Server functions](/docs/ref/js/tanstack-start#server-functions)).
> - Loader errors are sanitized in production. Always `await` reads inside the handler ([Loader error sanitization](/docs/ref/js/tanstack-start#loader-error-sanitization)).

## `@aronia-cms/tanstack-start`

The TanStack Start package provides the browser-safe components and hooks, and the server entry that mounts preview, revalidation, forms, and the page cache. For setup steps, see [Render a site with TanStack Start](/docs/how-to/tanstack-start-front-end). For how the pieces fit together, see [Headless front ends](/docs/topics/headless). See also [JavaScript packages](/docs/ref/js), [Astro package](/docs/ref/js/astro), [Caching](/docs/topics/caching), and [Cache headers and tags](/docs/ref/cache-headers).

```sh
npm install @aronia-cms/tanstack-start @aronia-cms/client
```

The package has two entry points. `@aronia-cms/tanstack-start` is safe in the browser. It re-exports `@aronia-cms/react`'s components and hooks (all except `PreviewBridge`, including `PageProvider` and `usePage`) and its types (except `RichTextMarks` and `RichTextNodes`), and adds `AroniaPreview`, `AroniaStatistics`, and `seoHead`.

It re-exports `Form` and the types `FormProps`, `FormContext`, `FormInputComponentProps`, and `FormInputComponents` from `@aronia-cms/forms/react`, and the form types `FormEntry`, `FormField`, `FormInput`, `FormMessages`, and `FormState` from `@aronia-cms/forms`. It also re-exports the React prop and head types: `ComponentItemProps`, `ComponentJsonLd`, `ComponentJsonLdRegistry`, `ComponentListProps`, `ComponentView`, `ComponentViewExtras`, `ComponentViewProps`, `ComponentViewPropsOption`, `ComponentViews`, `Edit`, `Editable`, `FieldHintProps`, `ImageProps`, `RichTextComponent`, `RichTextComponentJsonLd`, `RichTextComponentProps`, `RichTextComponents`, `RichTextProps`, `PageHead`, `StegaSegment`, `Template`, `TemplateHead`, `TemplateProps`, and `Templates`, plus `PreviewSession`, `AroniaHead`, `AroniaJsonLd`, and `AroniaStatisticsProps`.

`@aronia-cms/tanstack-start/server` reads cookies and sets response headers, so import it only from server functions and `src/server.ts`. The server entry also exports the types `AroniaHandlerOptions`, `FormsHandlerOptions`, `LoadedPage`, `RequestOptions`, `TagCache`, and `ContentSecurity`.

### `aroniaHandler` options

```ts
// src/server.ts
import handler, { createServerEntry } from "@tanstack/react-start/server-entry";
import { aroniaHandler } from "@aronia-cms/tanstack-start/server";

const aronia = aroniaHandler({ contentSecurity: { scripts: [] }, frameAncestors: [] });
export default createServerEntry({ fetch: (request) => aronia(request, (r) => handler.fetch(r)) });
```

`aroniaHandler(options)` wraps the app's request handler with preview routes, the revalidate endpoint, and the page cache for all other requests. Requests in preview bypass the cache.

| Option | Default | What it does |
| --- | --- | --- |
| `baseUrl` | `ARONIA_URL`, else `http://localhost:5180` in development only | The host's base URL. Outside development, the server does not start without one. If your client gets its address another way, pass `cms.baseUrl`. |
| `forms` | none | Mounts `POST /__aronia/form` for [forms](/docs/how-to/contact-form#5-draw-the-form). Requires `forms.visitorAddress(request)`, which has no default. The token is `forms.token` or `ARONIA_FORMS_TOKEN`, with the `forms:submit` scope. The site is `forms.site`, else the handler's `site`, else `main`, or the preview's site in preview. `forms.messages`, `forms.timeoutMs`, and `forms.path` adjust it. See [Forms handler options](/docs/ref/js/tanstack-start#forms-handler-options). |
| `contentSecurity` | none | Allowed external sources sent as `Content-Security-Policy`. See [`contentSecurity`](/docs/ref/js/tanstack-start#contentsecurity). |
| `frameAncestors` | `[]` | Origins allowed to embed the site in a frame alongside the site itself, such as `["https://partner.example.com"]`. See [the site's own headers](/docs/how-to/cms-hostname#the-site-s-own-headers). |
| `revalidateSecret` | `ARONIA_REVALIDATE_SECRET` | The revalidation webhook's secret. Without one, the revalidate endpoint returns `404`. |
| `cache` | An in-memory `createTagCache()` when a revalidate secret is set, outside development | The page cache. Pass `null` to turn it off. A cache you pass is used in development too. The default cache receives `tagHeader`, `maxTags`, and the handler's `site`, indexes full tags, and stores and sends the capped header. |
| `purge` | none | Additional purge callback run after the page cache. |
| `previewPath` | `/__aronia/preview` | Where the preview routes are mounted. |
| `revalidatePath` | `/__aronia/revalidate` | Where the revalidate endpoint is mounted. |
| `publicOrigins` | none | The site's own public origins (`https://www.example.com`), for a server behind a proxy whose request URL is an internal address. The preview entry and `POST /__aronia/form` accept these origins in their same-origin checks; `X-Forwarded-Host` is never trusted. |
| `secureCookie` | `true` | Marks the preview cookie `Secure`. |
| `tagHeader` | `Cache-Tag` | Response header carrying cache tags. The default cache reads, caps, and writes this header too. |
| `maxTags` | `200` | Maximum tags a page's `tagHeader` carries before collapsing to `s:{site}` and `x:{site}` for each site named by its tags or the resolved site. Applies with or without the page cache. The handler caps the union of the page's server functions' tags on the way out. |
| `statistics` | `true` | Handles `/__aronia/collect` for [statistics](/docs/how-to/statistics) components, counts bot fetches, and forwards batches to the CMS using `ARONIA_STATISTICS_TOKEN`. Without the token, nothing is sent. Set `false` to omit the endpoint. |
| `site` | none | The site an over-budget page belongs to when its tags name none and its server functions did not use `withRequest`, which passes the request's resolved site in the internal `Aronia-Site` header. |
| `deadlineMs` | `10000` | Maximum total time in milliseconds for all `loadPage` and `withRequest` reads in a request (including retries). Exceeding it throws `DeadlineError` (`unavailable`/`deadline`) with `no-store`. Pass `0` to disable, or override per client with `client.withDeadline(null)`. Preview routes, revalidation, statistics, and change feeds are exempt. |
| `visitor` | none | `(request) => Visitor | null | undefined | Promise<...>` returning the signed-in visitor's groups. Runs once per request before the cache (including with a preview cookie). Signed-in requests bypass the shared cache and send `private, max-age=0` (or `no-store` on error). Throwing returns `500` with `no-store`. Defaults to signed-out. |

Outside development, leaving `cache` at its default without a revalidation secret logs one warning on the first request naming `ARONIA_REVALIDATE_SECRET` and `cache: null` (the secret is never logged). Pass `cache: null` when a CDN or proxy caches pages, which also silences the warning.

In `aroniaHandler`, timer values exceeding the platform limit are capped. Requests with a preview cookie are never cached publicly (`private, no-store` for valid previews, at least `private, max-age=0` otherwise). Valid previews read the preview token's stack while rejected tokens fall back to the `visitor` hook, whose result propagates to `loadPage` and `withRequest` unless overridden. If `visitor` throws, the handler returns `500` with `no-store` and security headers.

#### Forms handler options

`aroniaHandler({ forms: { ... } })` accepts:

| Option | Default | What it does |
| --- | --- | --- |
| `visitorAddress` | (required) | `(request) => address | null | undefined | Promise<...>` returning the client IP after trusted proxies (never a raw visitor header) for rate limiting and spam checks. Omitting it throws `TypeError`. |
| `site` | Handler's `site`, else `main` (preview's site in preview) | Target site key, or `(request, previewToken) => string | Promise<string>`. |
| `token` | `ARONIA_FORMS_TOKEN` | Service token with the `forms:submit` scope, or a function returning it. |
| `timeoutMs` | `10000` | Maximum wait time for the CMS in milliseconds (also the upper limit). |
| `messages` | Built-in English and Norwegian | Additional localized visitor messages, or a function of the locale. |
| `path` | `/__aronia/form` | Route path for the forms endpoint. |

The handler resolves the CMS URL from its `baseUrl` option or `ARONIA_URL`.

#### `contentSecurity`

`contentSecurity` accepts source lists for `scripts`, `styles`, `images`, `media`, `fonts`, `connect` (fetch targets), `frames` (`<iframe>` sources), and `forms`. Each entry can be an origin (`https://plausible.io`), a scheme (`https:`), or an inline script hash (`'sha256-...'`). Passing `{}` allows nothing beyond [the default policy](/docs/how-to/cms-hostname#the-site-s-own-headers).

A source containing a space, comma, semicolon, or non-ASCII character stops the server from starting. Write internationalized hostnames in Punycode (`xn--`) form.

In TanStack Start, the router writes inline scripts, so give it its nonce. Without it, those scripts are blocked and the page does not hydrate:

```tsx
// src/router.tsx
import { createRouter } from "@tanstack/react-router";
import { routerNonce } from "@aronia-cms/tanstack-start";
import { routeTree } from "./routeTree.gen";

export const getRouter = () => createRouter({ routeTree, ssr: routerNonce() });
```

The handler lists the router's scripts by hash and removes the nonce from the HTML, so pages stay cacheable. Pages are not streamed, because the handler reads each page whole before sending it. A page that reaches the handler already compressed is passed through without the policy, logging a single warning. Compress responses after the handler.

### Server functions

- `loadPage(cms, path, options)` resolves a path for the catch-all route and returns `{ page, preview, site }`. A redirect is thrown as the router's `redirect`, a missing route as its `notFound`, a gone path (`410`) as `notFound` with status `410`, and a restricted page as `RestrictedError` with status `401` or `403`.
- `withRequest(cms, (client, preview) => ..., options)` runs other reads for the current request. The client is bound to the request's preview token and a tag collector, and the response gets `Cache-Tag` (the full set until `aroniaHandler` caps it) and `Cache-Control`. Several server functions in one page load share the request's tags. It passes the request's resolved site in the internal `Aronia-Site` header, which the handler removes before sending the response.
- `cacheAtMost(seconds, by?)` [shortens how long the page is cached](/docs/how-to/cdn#shorten-one-page-s-lifetime). Call it in a server function. The shortest limit of the request wins over every call's `cacheControl`.
- `pathInput(path)` validates a path sent to a server function.
- `clientForRequest(cms, request, { site, visitor })` returns a client bound to a request's site outside a page server function, using the same site-resolution rules without preview. Use it in server routes such as `/sitemap.xml` and `/robots.txt` in apps that serve several sites. It reads as a signed-out visitor unless you pass `visitor`. Mark an answer read for a signed-in visitor `private`.
- A request on a host that matches no site (in an app serving several, on an indexable site) returns not-found in `loadPage`.

### Forms helpers

`@aronia-cms/tanstack-start/server` also exports `formStateOf(formId, instance = 0)` (returning post-submission state after a non-JavaScript post or `303`, or `null` on a normal page), `currentFormPost()`, and `bypassesPageCacheForForm(request)`, along with the types `FormContext`, `FormPost`, and `FormState`.

### Loader error sanitization

TanStack Start serializes errors thrown in a loader into the page HTML. In production, `loadPage` and `withRequest` log the full error on the server and throw a sanitized `AroniaError` keeping only `status`, `code`, `reason`, and a generic message (stripping `detail`, `hint`, `fix`, `fieldErrors`, and `extensions`). `RestrictedError` passes through unchanged, and development builds keep full details. Always `await` reads inside the handler, because returning an unawaited promise skips sanitization.

```ts
// src/server/page.ts
import { createServerFn } from "@tanstack/react-start";
import { loadPage, pathInput } from "@aronia-cms/tanstack-start/server";
import { cms } from "./cms";

export const resolvePage = createServerFn({ method: "GET" })
  .validator(pathInput)
  .handler(({ data: path }) => loadPage(cms, path));
```

`loadPage` and `withRequest` take these options:

| Option | Default | What it does |
| --- | --- | --- |
| `baseUrl` | The client's `baseUrl` | The host's base URL, for the preview check. |
| `site` | none | Site ID to read in an app serving several sites. Without it, uses the client's site or [the request's site](/docs/ref/js/client#which-site-a-request-is-for) (the preview token's site, else the hostname's). The client is bound to it, and a page whose site was picked per request varies on `Host`. |
| `tagHeader` | `Cache-Tag` | The response header the cache tags go in. |
| `cacheControl` | `public, max-age=0, s-maxage=31536000, stale-while-revalidate=60` | `Cache-Control` for published pages. A failed read gets `no-store`, preview gets `private, no-store`, and a signed-in visitor gets `private, max-age=0`. A `private` or `no-store` set earlier wins. |
| `stega` | `true` | Requests stega marks in the admin preview. |
| `visitor` | none | The signed-in visitor's groups, or `null`. When omitted, uses the visitor returned by `aroniaHandler`'s `visitor` hook, else a signed-out visitor (cached publicly). |
| `deadlineMs` | none | Maximum time in milliseconds for the reads in this call. The earliest of this and the page view's deadline applies. `0` means no limit for this call. Values too large for a timer are capped. |
| `fetch` | The global `fetch` | A `fetch` implementation for the preview check. |

TanStack Start streams the page unless `contentSecurity` is set. Either way, stega marks are not automatically stripped from attributes or `<head>`. Clean values written there with `stegaClean`.

### Components

- `AroniaPreview` takes `session` and wraps the page. It provides the session to `useEditable` and `usePreview` and, in preview, mounts the badge, overlay, and bridge that calls `router.invalidate()` when a draft changes.
- `AroniaStatistics` takes `page` (from `loadPage`) and `preview`, or `missing` in the not-found component. Records page views (including client-side navigations) or 404s and renders nothing visible. A gone path (`410`) is not recorded as missing.
- `seoHead(page, options)` takes Astro's options, including `image`, `defaultImage`, `type`, `shareTitle`, `componentJsonLd` and `noIndex`, and returns TanStack Router's `head()` shape (`{ meta, links }`), with structured data as a `script:ld+json` entry. It writes `og:title`, `og:description`, `og:type` (default `website`), `og:url`, and `og:site_name`, then, with an image and origin (`site` or `baseUrl`), `og:image` (the page image or `defaultImage`, absolute on the site's origin), `og:image:alt`, `og:image:width`, `og:image:height`, and `twitter:card: summary_large_image`. `shareTitle` overrides `og:title`, empty values omitted, and text is cleaned of stega marks. `componentJsonLd`'s nodes follow the template's and never get `mainEntityOfPage`. `noIndex: false` never removes `noindex` for a preview or non-indexable page.

Source: https://getaronia.com/docs/ref/js/tanstack-start
