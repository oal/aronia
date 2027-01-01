# Cache headers and tags

Cache-Control headers, ETags, and cache tags emitted for pages, Query API responses, assets, and the CMS.

> **At a glance**
>
> Exact `Cache-Control` headers, ETags, and cache tags emitted by Aronia for CDN, reverse proxy, and page cache configuration.
>
> - Razor pages default to `public, max-age=0, s-maxage=31536000, stale-while-revalidate=60`. Previews return `private, no-store`, and signed-in readers receive `private, max-age=0` ([`Aronia.Razor` pages](/docs/ref/cache-headers#aronia-razor-pages)).
> - Public Query API reads default to `s-maxage=60` and `stale-while-revalidate=300`. Override them with `Aronia:Cache:SharedMaxAge` and `Aronia:Cache:StaleWhileRevalidate` ([Query API](/docs/ref/cache-headers#query-api)).
> - Versioned asset URLs are immutable for one year, while other asset requests use shorter or private lifetimes ([Assets](/docs/ref/cache-headers#assets)).
> - Admin, Authoring API, and sign-in responses are always `no-store` ([CMS pages and APIs](/docs/ref/cache-headers#cms-pages-and-apis)).
> - Above `Aronia:Cache:MaxTags` (200), the tag header collapses to `s:{site}` and `x:{site}`, and both must be purged ([Cache tags](/docs/ref/cache-headers#cache-tags)).

Every response built from published content includes headers that specify cache lifetime and the content items it depends on. See [Caching](/docs/topics/caching) for the three caching layers, and [Put a CDN in front](/docs/how-to/cdn) for CDN setup.

## `Aronia.Razor` pages

| Response | `Cache-Control` |
| --- | --- |
| A page, a redirect, a `404` or `410` that read content | `public, max-age=0, s-maxage=31536000, stale-while-revalidate=60` |
| A page, `/sitemap.xml`, or `/robots.txt` in preview | `private, no-store` |
| A page read for a signed-in visitor (with or without visibility groups), from a private site, or whose reads hit restricted content | `private, max-age=0` |
| A members-only page the visitor isn't allowed to see | `private, no-store` |
| An error, a response that read no content, or a request to a hostname that isn't the site's | `no-store` |
| A page endpoint (`{page}/{name}`) | As its page |
| `/sitemap.xml` | `public, max-age=0, s-maxage=3600, stale-while-revalidate=60` |
| `/robots.txt` | `public, max-age=0, s-maxage=3600` |

The `/sitemap.xml` and `/robots.txt` values apply on the site's origin when the locale has a configured origin. A private site's sitemap sends `private, max-age=0`, and a preview sends `private, no-store`. Off-origin or no-origin requests send `no-store` because their URLs come from the request. When a site is served per hostname or its paths omit the locale, both routes also send `Vary: Host` because each hostname has its own output.

Aronia preserves a whole-page `private` or `no-store` header set by application code or a template on status codes `200`, `300`\-`308`, `404`, and `410`. Any `5xx` response becomes `no-store`, and a named `private` header on a personal read is rewritten to `private, max-age=0`.

Aronia ignores CDN-only headers such as `CDN-Cache-Control` and `Surrogate-Control`. If the app sets one, omit it whenever `Cache-Control` is `private` or `no-store`. Otherwise, a CDN that prefers the CDN-only header can store previews and members-only pages.

Finished `200` `GET` and `HEAD` pages (excluding page endpoints) also carry a weak `W/"..."` ETag computed from the finished HTML. A request with a matching `If-None-Match` header receives `304`. No ETag is set when the response already has one, sets a cookie, or sends `no-store` (including previews). A page served from the Razor host's page cache replays its stored `ETag`.

The `CacheControl` option of `AddRazorSite<App>(...)` sets the public lifetime, and `CacheAtMost` shortens it for one page. See [Shorten one page's lifetime](/docs/how-to/cdn#shorten-one-page-s-lifetime).

## Query API

Headless front ends read published content from `/api/query/v1`. Engine content reads and standalone handlers send these `Cache-Control` headers:

| Response | `Cache-Control` |
| --- | --- |
| Published content, read anonymously | `public, max-age=0, s-maxage=60, stale-while-revalidate=300` |
| Read with a token, from a private site, or restricted content | `private, max-age=0` |
| A preview read (a preview token) | `private, no-store` |
| The change feed | `no-store` |
| `/schema` | (no `Cache-Control`) |
| `/media/policy` | `public, max-age=300` |
| `/graphql/schema` | `public, max-age=0, s-maxage=60` |
| GraphQL `POST` | `no-store` |
| `/health` | `no-store` |

Content reads from the Query API send a strong `ETag` (`If-None-Match` returns `304`) and `Vary: Authorization`. Problem responses send `Vary: Authorization` with no `ETag`.

Standalone handlers differ in their extra headers:

- `/media/policy` sets only `Cache-Control`.
- `/schema` and `/graphql/schema` set `ETag` and `Aronia-Schema`, with no `Vary`.
- `/health` sets `Aronia-Schema`, with no `ETag` or `Vary`.

Configure shared cache lifetimes in seconds with `Aronia:Cache:SharedMaxAge` and `Aronia:Cache:StaleWhileRevalidate`.

## Assets

Asset URLs under `/api/query/v1/assets/...` return `public, max-age=31536000, immutable` when all three conditions hold: the asset is public, the URL has no `access` parameter, and `?v=` is at least 8 characters matching a prefix of the current blob's SHA-256. Signed transform URLs (`sig=`) are also `immutable` when `?v=` matches. A non-matching `v` returns `404`. Every asset URL Aronia generates includes `?v=`.

Other asset requests use shorter or private lifetimes:

- Restricted asset: `private, max-age=<seconds left on its signed URL>`.
- Public asset with an `access` parameter: `private, max-age=3600`, even with `?v=`.
- Request without `v`: `public, max-age=60, s-maxage=300`.
- Preview asset: `private, no-store`.
- AVIF render not ready yet: serves WebP with `no-store` so the CDN does not cache WebP in place of AVIF.

To serve asset URLs from a separate host name, set `Aronia:Media:BaseUrl`. See [Serve assets from their own host name](/docs/how-to/cdn#serve-assets-from-their-own-host-name-optional).

## CMS pages and APIs

The admin UI pages, Authoring API, and sign-in and OAuth pages (`/auth`, `/oauth`) return `no-store`. Preview routes under `/__aronia/preview` return `private, no-store`.

The catalog reads `GET /api/authoring/v1/operations` and `GET /api/authoring/v1/operations/{name}`, and `openapi.json` under `/api/authoring/v1` and `/api/query/v1`, send no `Cache-Control` on success.

The redirect from `/admin` to `/admin/` sets no `Cache-Control`. Static assets and metadata routes are exceptions:

| Route | `Cache-Control` |
| --- | --- |
| Versioned static files and blob downloads | `immutable` or `private` |
| `/__aronia/preview/overlay.js` | `public, max-age=31536000, immutable` when `?v=` matches, otherwise `no-cache` |
| `/auth/assets/*` | `public, max-age=604800` |
| Identity stylesheet | `immutable` when `?v=` matches, otherwise `no-cache` |
| `/.well-known/*` metadata | `public, max-age=300` or `3600` |

## Cache tags

Responses list their cache tags as a comma-separated string. Successful Query API reads send tags in the configured header (`Cache-Tag` by default, when present) and in `meta.cacheTags`. Problem responses and the feed's `since=latest` response may carry no tags. Assets send the header only, with no `meta.cacheTags`.

| Tag | What it marks |
| --- | --- |
| `e:{id}` | Entries whose fields were returned, including expanded references and shared components. |
| `l:{site}:{type}:{locale}` | Listings, search, and singleton reads, so a page showing no singleton is purged when one is first published. |
| `r:{site}:{locale}` | Route sets, trees, and resolve misses. |
| `a:{anchorId}` | Pages mounted under a route anchor. |
| `s:{site}` | Singletons, and the site catch-all tag when a response exceeds the tag budget. |
| `x:{site}` | Responses whose tags exceeded `Aronia:Cache:MaxTags` (default `200`) and were collapsed. |

### Redirects, singletons, and misses

Publishing, changing, unpublishing, deleting, restoring, or rerouting a manual redirect emits `r:{site}:{locale}` for its site and for the locale its `from` path was in before and after the change. A page cache or CDN that indexes responses by tag drops cached redirects or misses at those addresses.

A singleton read that misses on a known singleton type carries `s:{site}` and `l:{site}:{type}:{locale}`, so the first publish of that type purges it. A typed read of a singleton whose type is not in the applied schema yet (while a schema plan is pending) carries `s:{site}` and `x:{site}` instead.

Everything a page reads adds its tags, including missing items. A `resolve` miss is tagged `r:{site}:{locale}`, so a `404` page is purged when the page appears. An address in the wrong letter case that matches carries the route's cache tags for every locale involved, and one that misses carries the tags of both lookups. A page endpoint reads the same way as its page, including cache tags. `/sitemap.xml` includes its routes' cache tags, so a publish purges it.

### Tag budget and collapsing

A response with more than `Aronia:Cache:MaxTags` tags (`200` by default) sends `s:{site}` and `x:{site}` instead of the full list. Both are purgeable tags with different scopes:

- `s:{site}` is the site-wide catch-all tag. Treat it as purging every page of that site.
- `x:{site}` is an exact tag marking a response whose tags were collapsed over the budget. Every publish, visibility change, schema change, and `content.reset` that can change the site's content emits `x:{site}`, so purging `x:{site}` removes collapsed pages without purging the rest of the site.

Keeping `x:{site}` as an ordinary tag rather than expanding it to `purge_everything` lets a CDN with tag limits still purge a large page. If the purge API counts tags, keep both tags in the request.

A headless front end's page cache indexes every tag a page read, even when the response header is capped at `maxTags` (`200` by default). Publishing one entry still purges a large page by its underlying `e:` tags, while `x:{site}` purges a page whose header was collapsed. `s:{site}` purges every page of the site, or every page when no site is known.

### Webhook delivery and CDN headers

A revalidate webhook carries these tags in `data.tags`. A publish with more tags than `Aronia:Webhooks:MaxTagsPerDelivery` (`250` by default) splits into several deliveries. See [Webhook deliveries](/docs/ref/webhook-deliveries).

Set `Aronia:Cache:TagHeader` to the header name your CDN reads:

```text
# Cloudflare (the default)
Aronia__Cache__TagHeader=Cache-Tag
# Akamai
Aronia__Cache__TagHeader=Edge-Cache-Tag
# Fastly
Aronia__Cache__TagHeader=Surrogate-Key
```

Aronia always separates tags with commas. Fastly's `Surrogate-Key` expects space-separated values, so configure Fastly to replace commas with spaces at the edge before reading the header.

## Settings

| Key | Default | What it changes |
| --- | --- | --- |
| `Aronia:Cache:TagHeader` | `"Cache-Tag"` | The response header that carries cache tags. |
| `Aronia:Cache:MaxTags` | `200` | The most tags one response carries before collapsing to `s:{site}` and `x:{site}`. |
| `Aronia:Cache:SharedMaxAge` | `60` | `s-maxage` in seconds for public Query API responses. |
| `Aronia:Cache:StaleWhileRevalidate` | `300` | `stale-while-revalidate` in seconds for public Query API responses. |

[Configuration](/docs/ref/configuration#query-api-caching-preview-and-graphql) lists every setting and default. [Caching](/docs/topics/caching) explains how these headers and tags are used by the Razor host's page cache, a headless front end's page cache, and a CDN.

Source: https://getaronia.com/docs/ref/cache-headers
