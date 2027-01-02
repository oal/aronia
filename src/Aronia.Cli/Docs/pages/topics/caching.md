# Caching

Where pages can be cached, what each cache stores, and how publishing invalidates them.

> **At a glance**
>
> Pages can be cached in the Razor host's memory, in a headless front end's memory, or at a CDN. Know which layer you are configuring before setting lifetimes or purge rules.
>
> - The Razor host's page cache is off by default (`Aronia:PageCache:Megabytes` is `0`). When enabled, publish events in the event log clear affected pages automatically ([The Razor host's page cache](/docs/topics/caching#the-razor-host-s-page-cache)).
> - A headless front end's page cache turns on only outside development when a revalidation secret is configured. A signed `revalidate` webhook to `/__aronia/revalidate` clears changed tags ([A headless front end's page cache](/docs/topics/caching#a-headless-front-end-s-page-cache)).
> - A CDN caches public responses using `Cache-Control`. Razor pages default to one year, so configure tag purging first or shorten `s-maxage` ([A CDN cache](/docs/topics/caching#a-cdn-cache)).
> - Previews and signed-in readers are never cached by any of the three layers. Bypass them at the CDN as well ([What is never cached](/docs/topics/caching#what-is-never-cached)).
> - Use a CDN instead of an in-memory page cache when you run multiple replicas, serve many pages, or need cached pages to survive restarts ([Which cache you need](/docs/topics/caching#which-cache-you-need)).

## Three places a page can be cached

A page can be kept in the memory of a Razor host, in the memory of a headless front end, or at a CDN. Each cache is separate. A publish can clear one and leave the others until their own lifetime ends.

| Cache | What it keeps | Default | Cleared by a publish |
| --- | --- | --- | --- |
| The Razor host's page cache | Finished Razor pages in each host's memory | Off. `Aronia:PageCache:Megabytes` defaults to `0`. | Each host follows the event log and drops the pages that read what changed. |
| A headless front end's page cache | Finished pages in each front-end process | On only with a revalidation secret, outside development. | The host sends a signed `revalidate` webhook to `/__aronia/revalidate`, which purges the changed tags. |
| A CDN cache | Public responses at the edge | None until you put a CDN in front. | The receiver of a `revalidate` webhook purges the changed tags at the CDN. |

All three caches work from the same cache tags. [Cache headers and tags](/docs/ref/cache-headers) lists the headers and tags Aronia sends, and [Put a CDN in front](/docs/how-to/cdn) has the CDN setup steps.

## The Razor host's page cache

The Razor host can keep finished pages in memory for a site with no CDN in front of it. Set `Aronia:PageCache:Megabytes` to the memory they may take. `0`, the default, keeps none. The setting is listed in [Configuration](/docs/ref/configuration#razor-page-cache-aronia-pagecache).

### What it keeps

- It keeps finished entry pages and answers them from memory with the headers they were rendered with. A hit carries `X-Aronia-Cache: hit`, and a fresh cacheable response carries `X-Aronia-Cache: miss`. Other responses omit the header.
- It caches only entry pages whose `Cache-Control` allows shared caching, and only when the site has a configured origin.
- It keeps a page for its `s-maxage` lifetime, or `max-age` when `s-maxage` is absent, up to 1 hour. A page with a cache limit carries that limit in its header, and hits send an `Age` header.
- It keeps at most eight variants per path.
- It stores pages up to the configured memory budget and evicts the least recently used page first. Pages larger than a quarter of the cache are not cached. Each host starts empty.

### How a publish clears it

The host follows the event log, so publishing drops the pages that read what changed on every host. This usually takes milliseconds and at most about two seconds where no signal comes. A host that stops reading the log stops answering from the cache after a minute.

`Aronia.Razor` has no built-in revalidation endpoint. The event log clears its page cache, not a webhook. A webhook clears a separate CDN cache.

A page that shows something no publish purges, such as a poll count, can shorten its own lifetime with `CacheAtMost`. [Shorten one page's lifetime](/docs/how-to/cdn#shorten-one-page-s-lifetime) has the Razor, Astro, and TanStack Start code.

### What is never cached

The Razor host's page cache always renders these responses fresh:

- Previews, including requests with a preview cookie.
- Pages for signed-in users or visitors with visibility groups.
- Requests for off-origin host names.
- Search results.
- Pages with a `nonce`, pages with `Cache-Control` set to `private` or `no-store`, pages that set a cookie, and pages that vary on any header other than `Host`, `Origin`, or `Accept-Encoding`.
- Pages where a template caught a failed read and rendered fallback content. Aronia also sends these with `Cache-Control: no-store` so a CDN does not cache them.
- Redirects, `404` and `410` responses, page endpoints, and your application's own pages.

> **Warning: Check for visitor-specific content before enabling the cache**
>
> Before enabling the cache, check that no template renders visitor-specific content, such as a name or basket from a cookie, or your application's own data. Any such page must set `Cache-Control: private` or `no-store`, just as it must behind a CDN.

## A headless front end's page cache

The Astro and TanStack Start adapters include an in-memory page cache, `createTagCache()`, keyed by URL and indexed by cache tag. Each front-end process keeps its own cache for sites with no CDN in front.

### When it is on

The built-in page cache and the signed revalidation endpoint at `/__aronia/revalidate` activate by default only when you configure a revalidation secret through `ARONIA_REVALIDATE_SECRET` or the middleware's `revalidateSecret` option.

- Without a secret, the endpoint returns `404` and the front end skips caching unless you pass `cache` explicitly. That prevents stale pages from getting stuck.
- Outside development, if you leave the default cache enabled without a secret, both adapters log one warning on the first request naming `ARONIA_REVALIDATE_SECRET` and `cache: null`. The secret itself is never logged. Pass `cache: null` to disable the cache without that warning, such as when a CDN caches pages instead.
- In development, when Vite sets `import.meta.env.DEV` or `NODE_ENV=development`, the default page cache is off so template changes appear on the next request. Any `cache` you pass explicitly still runs. Vitest also sets `import.meta.env.DEV`, so tests run without a default cache unless you pass one.

### What it keeps

It keeps `GET` responses that return `200`, carry tags, are public, set no cookie, and do not include `Vary: *`. `HEAD` requests are served from a cached `GET`. Responses include `X-Aronia-Cache: hit` or `miss`.

| Item | Option | Default and limit |
| --- | --- | --- |
| Entries kept | `maxEntries` | 1,000 pages, evicting the oldest first. |
| Body bytes kept | `maxBytes` | 64 MiB of uncompressed bodies, evicting the oldest first. A single body larger than a quarter of the limit, 16 MiB by default, is not cached. |
| Lifetime | `ttlMs` | One hour unless a publish purges the page. |
| Variants per path | `maxVariantsPerPath` | 8\. |
| Cache key | Fixed | The path and sorted query string, without tracking parameters `utm_*`, `gclid`, `fbclid`, `msclkid`, `mc_cid`, and `mc_eid`. |
| Tag header | `tagHeader` | `Cache-Tag`, which the cache reads, caps, and writes. |
| Tags in the stored and sent header | `maxTags` | 200\. The cache still indexes every tag the page read. |
| Site for the tag budget | `site` | None. Used when a page's tags name no site. Astro passes a function of the request, and TanStack Start passes its `site` option. |
| Bypass | `bypass` | None. Skips the cache for matching requests. |

To raise the limits, create a cache with your own options and pass it as `cache` to `aroniaMiddleware` or `aroniaHandler`. Keep the revalidate webhook configured so a publish still purges it:

```ts
import { createTagCache } from "@aronia-cms/client";
import { aroniaMiddleware } from "@aronia-cms/astro";
// cms is your AroniaClient.
export const onRequest = aroniaMiddleware(cms, {
  cache: createTagCache({ maxEntries: 5000, maxBytes: 256 * 1024 * 1024 }),
});
```

You can also use the cache directly. `handle` renders on a miss, and `purge` drops pages by tag:

```ts
const cache = createTagCache();
const response = await cache.handle(request, (request) => render(request));
cache.purge(["e:0195f3a2-…"]); // `s:{site}` drops the whole site; `x:{site}` drops collapsed pages
```

`handle(request, render, { deadline })` also accepts a page view's deadline in epoch milliseconds, where `0` or `null` means no limit. A request waiting for another request's render stops waiting at the deadline and renders the page itself. A failed or uncacheable render is never handed to waiting requests or stored, and the next request tries again.

### How a publish clears it

When content is published, the host sends a signed [revalidate webhook](/docs/topics/webhooks) with the affected cache tags. The endpoint verifies the signature and purges only the pages that read those entries, so the next visitor gets fresh HTML while unrelated pages stay cached.

- `s:{site}` purges every page of the site.
- `x:{site}` marks any response whose tags were collapsed over the tag budget, and purges those collapsed pages.
- Pass the adapter a `purge` function to purge a CDN's cache by tag as well.
- If a page's tag or site is purged while the page is rendering, the response is still sent to the visitor, but the cache does not store it.

> **Warning: A publish during a render can cache a stale page**
>
> For a page cache in a shared store, record a ticket before rendering, keep the purge record in the same store, and skip storing when a tag the page read was purged after that ticket. Check the record and write the page in one atomic step. Otherwise, a publish during a render can leave the stale page cached until it expires.

To set up revalidation in production, follow [Receive revalidation deliveries](/docs/how-to/receive-webhooks#receive-revalidation-deliveries) to register the webhook and set its signing secret as `ARONIA_REVALIDATE_SECRET`.

Published pages are sent with `public, max-age=0, s-maxage=31536000, stale-while-revalidate=60` via the `cacheControl` option. Preview responses use `private, no-store`, and responses for signed-in visitors use `private, max-age=0`. A page that shows something no publish purges can shorten its own lifetime with `cacheAtMost`.

The same rules apply to TanStack Start's `aroniaHandler`. Pass `cache: null` to keep the revalidation endpoint while delegating caching to an external CDN.

Each process has its own cache, and a revalidate webhook reaches only one instance, so replicas can briefly serve different pages after a publish. Use a CDN instead when you run several front-end replicas, serve many pages, or need pages cached across restarts. Set `cache: null` and pass `purge` to purge your CDN by tag.

Both adapters cap the page's tag header at `maxTags`, which defaults to 200. Larger tag sets collapse to `s:{site}` and `x:{site}` in the header while the page cache keeps the full set. See the [JavaScript packages reference](/docs/ref/js) for all options.

## A CDN cache

A CDN in front of your site serves most requests from the edge, so the host and database only handle cache misses. Every public Aronia content response, including pages, Query API reads, and assets, includes `Cache-Control` and cache tags when it read content. See [Cache headers and tags](/docs/ref/cache-headers) for the exact values.

The CDN keeps each public response until its lifetime ends or you purge it. Razor pages default to a one-year edge lifetime (`s-maxage=31536000`), which assumes your CDN purges pages on publish. Query API responses default to 60 seconds, and versioned asset URLs are immutable for a year. Previews return `private, no-store`, signed-in readers get `private, max-age=0`, and admin and sign-in pages return `no-store`.

### How a publish clears it

When a `revalidate` webhook is configured, publishing changes, updating the schema, or running `content.reset` sends the signed [revalidate webhook](/docs/topics/webhooks) with the affected cache tags. A publish with more tags than `Aronia:Webhooks:MaxTagsPerDelivery`, 250 by default, splits into multiple deliveries with at most that many tags each. Your receiver verifies the Standard Webhooks signature, purges those tags at the CDN, and returns `2xx`. Any other response triggers retries with backoff, so return an error if the CDN purge fails or hits a rate limit.

In a Razor site, there is no separate front-end server to receive the webhook, so point it at a small receiver that calls your CDN's purge API. In a headless setup, the front end itself receives it at `/__aronia/revalidate`. Pass a `purge` callback to purge the CDN as well. [Purge by tag on publish](/docs/how-to/cdn#3-purge-by-tag-on-publish) has the code for both.

If nothing purges your CDN, shorten `s-maxage` with `CacheControl` in `AddRazorSite<App>(site => …)`, or per page with `CacheAtMost`, so edits appear within a few minutes. Set up tag purging before putting a CDN in front, because the default lifetime is a year. See [Choose a lifetime](/docs/how-to/cdn#1-choose-a-lifetime).

A CDN helps when visitors are far from your server, when traffic exceeds what the server can answer, or when pages must stay up while the host restarts. Even when the CDN respects `Cache-Control`, configure it to bypass CMS paths, preview cookies, your sign-in cookie, and authenticated Query API requests. See [Pass private requests through](/docs/how-to/cdn#2-pass-private-requests-through) for the bypass rules.

## Site-only hosts and replicas

A [site-only host](/docs/how-to/site-only-hosts) is a Razor host with `Aronia:Roles=site`. It keeps no in-memory page cache by default because `Aronia:PageCache:Megabytes` is `0`. If you raise that setting, each replica keeps its own in-memory page cache and purges it by following the event log. Apart from that, the only rendered-content state each replica keeps in memory is the image transforms it rendered itself. Replicas also keep token-validation state in memory.

Pages from a site-only host include `Cache-Tag` and `Cache-Control` headers for a shared cache or CDN in front of them. A public page defaults to `public, max-age=0, s-maxage=31536000, stale-while-revalidate=60`, so a CDN caches it until purged.

To purge the CDN on publish, register a `revalidate` [webhook](/docs/topics/webhooks) on the CMS host. Point it at an endpoint that purges your CDN by tag, such as a small worker at your CDN. The CMS host's worker sends one revalidation per publish, regardless of how many site-only hosts you run. A publish with more cache tags than `Aronia:Webhooks:MaxTagsPerDelivery`, 250 by default, splits into multiple deliveries with at most that many tags each.

`Aronia.Razor` has no built-in revalidation endpoint. Its optional in-memory page cache is purged by following the event log, not by an endpoint. The webhook purges the separate CDN cache.

> **Tip: Shorten s-maxage if nothing purges the CDN**
>
> If nothing purges your CDN, shorten `s-maxage` with `CacheControl` in `AddRazorSite<App>(site => …)` so the CDN does not serve outdated pages after a publish. To shorten it on individual pages instead of the whole site, set `CacheAtMost(TimeSpan)` on a page or component.

## What is never cached

Previews and pages read for a signed-in visitor are not stored by any of the three caches.

| Request | Razor host page cache | Headless front end page cache | CDN cache |
| --- | --- | --- | --- |
| Preview | Rendered fresh, never cached | Bypasses the cache | Sent `private, no-store`. Bypass preview cookies and the `aronia_slot` query parameter. |
| Signed-in visitor or visibility groups | Never cached | Bypasses the cache | Sent `private, max-age=0`. Bypass your sign-in cookie. |
| Members-only page the visitor cannot see | Not cached | Not cached | Sent `private, no-store`. |
| Error or untagged answer | Not cached | Not stored | Sent `no-store`. |
| Admin, sign-in, OAuth, and Authoring API | Not cached | Not cached | Sent `no-store`. |
| Query API with a token or for a private site | Not cached | Not stored | Sent `private, max-age=0`. |
| Change feed and GraphQL `POST` | Not cached | Not stored | Sent `no-store`. |

A headless front end's page cache stores only `GET` responses that return `200`, carry tags, are public, set no cookie, and do not include `Vary: *`. The Razor host's page cache uses the exclusion list above. The CDN relies on `Cache-Control`, and its bypass rules keep admin, preview, and signed-in paths out even if a CDN ignores `Vary: Cookie` or `Vary: Authorization`. [Cache headers and tags](/docs/ref/cache-headers) lists every header value.

## Which cache you need

| Setup | Recommended cache |
| --- | --- |
| A Razor site on one host | Use the Razor host's page cache by setting `Aronia:PageCache:Megabytes` above `0`. Publishing clears it with no webhook. A single-server Razor site may not need a CDN. |
| A headless front end on one server | Use the front end's page cache. Register a `revalidate` webhook and set its secret as `ARONIA_REVALIDATE_SECRET`. |
| Distant visitors, high traffic, or uptime during restarts | Add a CDN in front of your host. |
| Several headless replicas, or pages cached across restarts | Use a CDN instead of the front-end page cache. Set `cache: null` and pass the adapter a `purge` callback. |
| A CDN with a page cache | Run both together. Both page caches enforce a page's cache limit and send an `Age` header so the CDN does not restart the clock. |

Behind a CDN that counts `Age` per RFC 9111, the combined cache respects the page's cache limit. A CDN that ignores `Age` can keep a page up to twice as long.

See [Put a CDN in front](/docs/how-to/cdn) for the setup steps and [Cache headers and tags](/docs/ref/cache-headers) for every response value.

Source: https://getaronia.com/docs/topics/caching
