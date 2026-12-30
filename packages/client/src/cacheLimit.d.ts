/**
 * The response header an adapter marks a limited page with, its value the limit in seconds: the page cache keeps the
 * page no longer than that, nor than its `Cache-Control` says. The adapters take it off the answer.
 */
export declare const LIMITED_HEADER = "Aronia-Limited";
/** The response header a development answer carries when a page or component limited its cache. */
export declare const PAGE_CACHE_LIMIT_HEADER = "X-Aronia-Cache-Limit";
/** The largest limit, in seconds, written into Cache-Control: the largest signed 32-bit integer. */
export declare const MAX_CACHE_LIMIT_SECONDS = 2147483647;
/**
 * Checks a page cache limit and returns it in whole seconds, rounded down and capped at MAX_CACHE_LIMIT_SECONDS. Zero,
 * a negative number and anything under a second are 0, which keeps the page out of caches: a limit computed from "until
 * the next event" gets there by itself. NaN and infinity are refused.
 */
export declare function checkCacheLimit(seconds: number): number;
/**
 * The shared fresh lifetime a `Cache-Control` states, in seconds: `s-maxage`, else a `max-age` above zero (`max-age=0`
 * alone speaks to browsers, which ask again, and says nothing about how long the page cache keeps a page). Null when it
 * states none or is private or no-store; 0 for `no-cache` or `s-maxage=0`.
 */
export declare function cacheLifetimeSeconds(cacheControl: string | null | undefined): number | null;
/**
 * Applies a page cache limit to a `Cache-Control` value: the shortest freshness wins, and `stale-while-revalidate`
 * and `stale-if-error` never reach past the limit. Without a limit the original string comes back unchanged. `private`
 * and `no-store` win over the limit. A limit under a second is `no-store` (`private, no-store` where it was private).
 */
export declare function applyCacheLimit(cacheControl: string, limitSeconds: number | null | undefined): string;
/** A page's limits while it is made: the shortest wins, and who set it is kept for development. */
export interface PageCacheLimit {
    /** The shortest limit set so far, in whole seconds; null when none was. */
    readonly seconds: number | null;
    /** Records a limit. After `close()` it throws in development, and is logged and ignored otherwise. */
    atMost(seconds: number, by?: string): void;
    /**
     * Takes over the limit of an answer made inside this page view (a page rewritten to), and how old that answer already
     * is when it came from the page cache.
     */
    include(response: Response): void;
    /** Applies the limit to a `Cache-Control` value (unchanged when none was set). */
    apply(cacheControl: string): string;
    /**
     * The response with the limit applied: its `Cache-Control` capped, marked with the seconds for the page cache and, in
     * development, naming the limit. The response itself when no limit was set.
     */
    applyTo(response: Response): Response;
    /** Says the response's headers are final: later limits can't change them. */
    close(): void;
    /** What the development header shows: `<seconds>; set by <names>`, or null when no limit was set. */
    describe(): string | null;
}
export interface PageCacheLimitOptions {
    /** Throws on a limit after `close()` (the default is `isDevelopment()`); otherwise a late limit is logged and ignored. */
    development?: boolean;
}
/** Creates the limit state of one page view. */
export declare function createPageCacheLimit(options?: PageCacheLimitOptions): PageCacheLimit;
