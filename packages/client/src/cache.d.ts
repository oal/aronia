/**
 * The response header the adapters name a page's origin in (a site whose paths name the locale, or that has one): the
 * page cache serves the page from its cache on that host only, so an alias's request reaches the app and its redirect.
 */
export declare const ORIGIN_HEADER = "Aronia-Origin";
/**
 * The response header the adapters use to pass the request's resolved site to the page cache and the tag budget; the
 * adapters remove it before the response leaves. Astro also passes its site through `TagCacheOptions.site`.
 */
export declare const SITE_HEADER = "Aronia-Site";
/**
 * The response header the adapters name a page's entry in (`{entryId};{locale}`), for the statistics' count of bots'
 * fetches: the page cache keeps it with the page, and the adapters remove it before any response leaves.
 */
export declare const ENTRY_HEADER = "Aronia-Entry";
/**
 * A response no shared cache may keep where its status says something went wrong, whatever `Cache-Control` was set before the
 * status was known; a page, a redirect, a not-found (404) or gone (410) is as it was. The adapters send every response through it.
 */
export declare function uncachedError(response: Response): Response;
/**
 * Whether a host name is a machine's rather than a site's: an IP address (a pod's, a load balancer's health check) or
 * `localhost` (and `*.localhost`).
 */
export declare function isProbeHost(hostname: string): boolean;
export interface TagCacheOptions {
    /** How long a page is kept without a purge, in milliseconds. Default one hour: a publish purges, not expiry. */
    ttlMs?: number;
    /** The most pages kept (the oldest go first). Default 1000. */
    maxEntries?: number;
    /** The most bytes of bodies kept (the oldest go first). Default 64 MiB. A body larger than a quarter of it isn't kept. */
    maxBytes?: number;
    /**
     * The most variants kept per path, across query strings and the headers a page varies on (`Vary: Host` included).
     * Default 8. A further one takes the place of an expired one, else of the one with a query string used longest ago:
     * never of the address without one (when only such are kept, the further one is rendered and not kept). The host isn't part of the default key, so made-up `Host`
     * headers share the path's one page; a page that varies on it says so (`Vary: Host`), and the adapters keep pages
     * for hosts that are no origin of the site out of caches (`no-store`), so they never take a variant.
     */
    maxVariantsPerPath?: number;
    /**
     * The cache key of a URL. Default: the path and the query string sorted, without tracking parameters (`utm_*`,
     * `gclid`, `fbclid`, `msclkid`); the host only for pages that vary on it (`Vary: Host`: a site with a host per locale
     * serves a different page at "/" on each). Return the same key for URLs the app renders the same, e.g. `url.pathname`
     * to ignore the query string entirely.
     */
    key?: (url: URL) => string;
    /** The response header that carries the page's cache tags. Default `Cache-Tag`. */
    tagHeader?: string;
    /** The most tags a page's header carries before they collapse to `s:{site}` and `x:{site}`. Default 200. */
    maxTags?: number;
    /**
     * The site the page belongs to when its tags name none (the bound client's site), used when the tag budget collapses
     * them. A function gets the request, for a site resolved per request.
     */
    site?: string | ((request: Request) => string | null | undefined);
    /** Requests that must never be served from (or stored in) the cache, such as preview requests. */
    bypass?: (request: Request) => boolean;
    /** The current time in milliseconds (for tests). */
    now?: () => number;
}
/** Options for one request through the page cache. */
export interface TagCacheHandleOptions {
    /**
     * The latest this request may wait for another request's render (epoch milliseconds), such as a page view's deadline.
     * Past it, or at it, the request stops waiting and renders the page itself (its reads then fail at once if its own
     * page limit has run out). `null` or `0`: no limit beyond the cache's own two seconds.
     */
    deadline?: number | null;
}
export interface TagCache {
    /**
     * Serves a GET from the cache, or renders it with `render` and keeps it when it is cacheable (200, tagged, public,
     * no `Vary: *`). A HEAD is answered from a kept GET without a body, or rendered and never kept.
     *
     * GETs for a page that isn't kept, at the same host and key, share one render: the others wait for it and are
     * answered from the cache if the page was kept. One that ends with nothing kept for now (a purge came meanwhile, its
     * visitor left) is taken over by one of them; a failed or uncacheable one lets each render its own. A request waits
     * for at most two renders and two seconds in all, then renders alone. A page whose last render couldn't be kept isn't
     * waited for, and with `ttlMs: 0`, where nothing is answered from the cache, none is.
     */
    handle(request: Request, render: (request: Request) => Response | Promise<Response>, options?: TagCacheHandleOptions): Promise<Response>;
    /** Drops every page tagged with one of the tags (`s:{site}`: every page of the site). Returns how many went. */
    purge(tags: readonly string[]): number;
    /** How many pages are kept. */
    readonly size: number;
    /** How many bytes of bodies are kept. */
    readonly bytes: number;
    /** Drops everything. */
    clear(): void;
}
/**
 * Applies the tag budget to a page's tags (docs/spec/06-api.md#caching): unchanged up to `max`, else `s:{site}` and
 * `x:{site}` for each site named by the tags' `r:`, `l:`, `s:` and `x:` tags or given in `sites` (the bound client's
 * site). Every publish that can change a site's content emits `x:{site}`, so a collapsed response is still purged.
 * A `max` below 1 is treated as 1, so a page still carries at least one tag a publish can purge.
 */
export declare function budgetTags(tags: readonly string[], sites?: readonly string[], max?: number): string[];
/** The default key: the path and its query string sorted, tracking parameters dropped (the host only through `Vary: Host`). */
export declare function defaultCacheKey(url: URL): string;
/** Creates an in-memory page cache indexed by cache tag. */
export declare function createTagCache(options?: TagCacheOptions): TagCache;
