# Headless front ends

Astro and TanStack Start over the Query API: the catch-all route, templates, the page cache, and revalidation.

> **At a glance**
>
> A headless front end runs separately from the CMS host and reads published content over the Query API. Aronia has adapters for Astro (`@aronia-cms/astro`) and TanStack Start (`@aronia-cms/tanstack-start`), and framework-agnostic packages for any other framework.
>
> - Each adapter gives a catch-all helper (`resolvePage` for Astro, `loadPage` for TanStack Start) with a template registry per page type, a request-scoped client that sets `Cache-Tag` and `Cache-Control`, a page cache purged by tag through `/__aronia/revalidate`, and preview routes, badge, and click-to-edit ([Astro](/docs/topics/headless#astro), [TanStack Start](/docs/topics/headless#tanstack-start)).
> - Follow [Render a site with Astro](/docs/how-to/astro-front-end) or [Render a site with TanStack Start](/docs/how-to/tanstack-start-front-end) to set up a project. Every option is in the [JavaScript packages reference](/docs/ref/js), [Astro package](/docs/ref/js/astro), and [TanStack Start package](/docs/ref/js/tanstack-start).
> - Every page view in Astro, TanStack Start, and Razor shares a 10-second request deadline by default. Configure `deadlineMs` or `RazorSiteOptions.PageTimeout`, or pass `0` to disable it ([Time limits](/docs/topics/headless#time-limits)).
> - Other frameworks wire `@aronia-cms/client`, `@aronia-cms/richtext`, `@aronia-cms/preview`, `@aronia-cms/react`, and `@aronia-cms/forms` directly ([Other frameworks](/docs/topics/headless#other-frameworks)).
> - With pages rendered elsewhere, the host serves only the APIs, the admin, and sign-in, so it can compile as a native AOT binary ([The host on its own](/docs/topics/headless#the-host-on-its-own)).

A headless front end runs separately from the CMS host and reads published content over the [Query API](/docs/ref/query-api). Aronia has adapters for two server-rendering frameworks, Astro (`@aronia-cms/astro`) and TanStack Start (`@aronia-cms/tanstack-start`), and framework-agnostic packages for any other. Each adapter gives the front end:

- a helper for the catch-all route: `resolvePage` (Astro, for the starter's `src/pages/[...path].astro`) or `loadPage` (TanStack Start, called from a server function for the starter's `$.tsx` route), and a registry with one template per page type;
- a request-scoped client whose reads set the page's `Cache-Tag` and `Cache-Control` headers;
- a page cache that a publish purges by tag, through a signed revalidation endpoint;
- the preview routes, the preview badge, and click-to-edit (see [Live preview and click-to-edit](/docs/topics/preview)).

The steps for each framework are in [Render a site with Astro](/docs/how-to/astro-front-end) and [Render a site with TanStack Start](/docs/how-to/tanstack-start-front-end). Every option is in the [JavaScript packages reference](/docs/ref/js), the [Astro package](/docs/ref/js/astro), and the [TanStack Start package](/docs/ref/js/tanstack-start).

## Astro

`@aronia-cms/astro` provides middleware, catch-all route resolution, and rendering components for Astro sites rendered on demand (`output: "server"`; the starter uses `@astrojs/node`). The middleware handles preview, revalidation, and statistics requests and attaches the request-scoped client to `Astro.locals.aronia`. The catch-all page `src/pages/[...path].astro` calls `resolvePage` and renders the template registry, and `@aronia-cms/astro/loader` integrates static builds with Astro's content layer. In an app serving several sites, the middleware selects the request's site from the preview token or the host name. See [Render a site with Astro](/docs/how-to/astro-front-end) for the steps, [Several sites](/docs/how-to/astro-front-end#several-sites) for the host handling, and [Astro package](/docs/ref/js/astro) for the options.

## TanStack Start

`@aronia-cms/tanstack-start` re-exports React components and hooks from `@aronia-cms/react`, plus `AroniaPreview`, `AroniaStatistics`, `seoHead`, `routerNonce`, and `Form`. Its `/server` entry point adds the server helpers, including `aroniaHandler`, `loadPage`, `withRequest`, `clientForRequest`, and `pathInput`. `aroniaHandler` wraps TanStack Start's own request handler and runs the preview routes, the revalidation endpoint, the statistics collect endpoint, and then the page cache. `loadPage` and `withRequest` select the site per request in an app serving several sites. See [Render a site with TanStack Start](/docs/how-to/tanstack-start-front-end) for the steps, [Several sites](/docs/how-to/tanstack-start-front-end#several-sites) for the host handling, and [TanStack Start package](/docs/ref/js/tanstack-start) for the options.

## Time limits

Every page view in Astro, TanStack Start, and Razor shares a single request deadline (10 seconds by default). This budget covers site lookup, route resolution, page and component reads, and any error-page reads, including all retries. Configure it with `deadlineMs` (`aroniaMiddleware`, `aroniaHandler`, `loadPage`/`withRequest`, or `withDeadline`) in JavaScript, or `RazorSiteOptions.PageTimeout` in Razor. Pass `0` to disable it.

### When a deadline expires

When the deadline expires, active reads fail immediately with `DeadlineError` (`unavailable`/`deadline`, status `0`) in JavaScript, or `Aronia.Reading.PageTimeoutException` in Razor (derived from `TimeoutException`, which Blazor does not mistake for cancellation). Subsequent reads on the error page fail without starting.

The site responds with its error page (`500` or `503`), `Cache-Control: no-store`, and security headers, and never caches the error. In Razor, if the deadline expired before rendering finished, the response is always `503` even if a template caught the exception. The limit also applies in development (cold compiles or debugger pauses count toward it). If a `site()` or `sites()` refresh hits the deadline, the client falls back to a cached response from the last 24 hours, and a late response fills the cache only if no newer read has answered.

### Retries and shared reads

`timeoutMs` (10 seconds) and `retries` (1) still govern each individual attempt within the overall deadline. Timeouts are never retried (only connection failures and `502`, `503`, `504` responses retry), including during static builds and the Astro content loader. Raise `timeoutMs` if slow build reads time out; raising `deadlineMs` helps only when the deadline was the binding limit.

One visitor hitting their deadline does not abort a shared in-flight read for other visitors; that caller stops waiting, and new callers start a fresh read. To opt an individual route out of the deadline, call `withDeadline(null)` on the request client in Astro or TanStack Start, or pass `SiteRequest.CancellationToken` to custom reads in Razor.

### Exemptions and visitor hooks

Static builds, codegen, preview routes and streams, statistics, and change feeds are not page views and have no deadline.

Astro and TanStack Start always invoke the `visitor` hook, even when a preview cookie is present (valid previews still read the token's stack, while rejected tokens fall back to the hook's visitor). Razor skips `VisitorGroups` on valid previews. In all three frameworks, requests with a preview cookie are never cached publicly (`private, no-store` for valid previews, at least `private, max-age=0` otherwise).

If the visitor hook throws, the server returns `500` with `no-store` and security headers rather than a cached public page (using the site's error page in Astro and Razor, and a short built-in page in TanStack Start). Hook execution time counts toward the deadline, though the hook itself is not aborted. See [JavaScript packages reference](/docs/ref/js/client#createclient-options) for client options.

## Caching and revalidation

Every read returns the cache tags of the entries it read, and each headless adapter purges only the pages that read changed entries when a signed [revalidation webhook](/docs/topics/webhooks) reaches `/__aronia/revalidate`. The built-in in-memory page cache turns on outside development only when a revalidation secret is configured. [Caching](/docs/topics/caching) explains the three places a page can be cached, the tag budget, and how a publish clears them.

## Other frameworks

Any server-rendering framework can use the framework-agnostic packages directly:

| Package | Purpose |
| --- | --- |
| `@aronia-cms/client` | Reads the Query API with typed queries and resolves paths (`cms.resolve`). Includes SEO helpers (`canonicalUrl`, `alternateLinks`, `jsonLd`, `sitemap`, `robots`), image helpers, the revalidation handler (`createRevalidateHandler`), and the page cache (`createTagCache`). |
| `@aronia-cms/richtext` | Renders rich text to HTML (`toHtml`) and converts to and from Markdown. |
| `@aronia-cms/preview` | Handles preview routes (`handlePreviewRequest`), reads a request's preview session, and provides stega helpers, editable attributes, and the browser bridge and overlay. |
| `@aronia-cms/react` | Provides React components for any React framework. |
| `@aronia-cms/forms` | The framework-free contract of `POST /__aronia/form` and React and Astro components that draw the forms editors build; see [Add a contact form](/docs/how-to/contact-form). |

Wire them as the adapters do: run `handlePreviewRequest` and the revalidation handler first, read through a client bound to the request's preview token and a tag collector, and copy the tags to the response's `Cache-Tag` header. When you wire `createTagCache` and `handleRevalidate` yourself, call `forgetReads()` from `@aronia-cms/client` in the `purge` callback before `cache.purge(tags)`, so a page rendered after the webhook does not join a read that began before it. The [JavaScript packages reference](/docs/ref/js) lists every export.

## The host on its own

With the pages rendered elsewhere, the host serves only the APIs, the admin, and sign-in. That lets you compile it to a native binary, which isn't possible for a host with a Razor site. See [Publish a native AOT host](/docs/how-to/native-aot).

Source: https://getaronia.com/docs/topics/headless
