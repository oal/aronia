// A page cache keyed by URL and indexed by cache tag: what a self-hosted front end (Node, srvx, Nitro) uses when no
// CDN sits in front of it, and what proves a publish purged a page rather than letting it expire. A purge by tag drops
// every page that showed anything tagged with it (`s:{site}` drops the site). A CDN purge plugs in beside it through
// `handleRevalidate`'s `purge` (docs/spec/07-frontend.md#caching-and-revalidation).
//
// Only GET responses are stored; a HEAD is answered from a stored GET (headers, no body) or passed through. The cache
// is bounded by entries and by bytes, keeps a few query-string variants per path (tracking parameters dropped, the rest
// sorted), and honours `Vary` (`Vary: *` is never stored; other named headers become part of the key, `Vary: Host` the
// URL's host: what the adapters send on a site with a host per locale, where "/" is a different page on each host).
// A page that names its site's origin (`Aronia-Origin`, which the adapters send on other sites) is served from the
// cache on that origin's host only (and to a probe host): a request on an alias renders, so it gets the alias's redirect.

import { cacheLifetimeSeconds, LIMITED_HEADER } from "./cacheLimit.js";

/**
 * The response header the adapters name a page's origin in (a site whose paths name the locale, or that has one): the
 * page cache serves the page from its cache on that host only, so an alias's request reaches the app and its redirect.
 */
export const ORIGIN_HEADER = "Aronia-Origin";

/**
 * The response header the adapters use to pass the request's resolved site to the page cache and the tag budget; the
 * adapters remove it before the response leaves. Astro also passes its site through `TagCacheOptions.site`.
 */
export const SITE_HEADER = "Aronia-Site";

/**
 * The response header the adapters name a page's entry in (`{entryId};{locale}`), for the statistics' count of bots'
 * fetches: the page cache keeps it with the page, and the adapters remove it before any response leaves.
 */
export const ENTRY_HEADER = "Aronia-Entry";

/**
 * A response no shared cache may keep where its status says something went wrong, whatever `Cache-Control` was set before the
 * status was known; a page, a redirect, a not-found (404) or gone (410) is as it was. The adapters send every response through it.
 */
export function uncachedError(response: Response): Response {
  const cacheControl = response.headers.get("Cache-Control");
  if (response.status < 400 || response.status === 404 || response.status === 410 || cacheControl === null || /\b(private|no-store)\b/i.test(cacheControl)) return response;
  const headers = new Headers(response.headers);
  headers.set("Cache-Control", "no-store");
  return new Response(response.body, { status: response.status, statusText: response.statusText, headers });
}

/** The most hosts a cache remembers as rendering an origin's pages rather than redirecting. */
const MAX_SHARED_HOSTS = 64;

/** The most purged tags remembered for renders under way; past it those renders aren't kept. */
const MAX_PURGED = 20_000;

/** The longest a request waits for another's render of its page before it renders the page itself. */
const MAX_WAIT_MS = 2_000;

/** The most renders a request waits for: the one it found and one that took it over. Then it renders alone, so they don't queue. */
const MOST_RENDERS_WAITED = 2;

/** How many refusals are remembered: a table of a fixed size, so no address a visitor makes up takes memory. */
const REFUSALS = 4096;

/** A render that others wait for: they are never given its response, only what the cache kept. */
interface Render {
  since: number;
  /** Resolves with whether to look for the page again (and render it if it isn't there), or for each to go on alone. */
  ended: Promise<boolean>;
  end: (again: boolean) => void;
}

/** What `ended` says, or false when it hasn't within `ms`. */
function within(ended: Promise<boolean>, ms: number): Promise<boolean> {
  if (ms <= 0) return Promise.resolve(false);
  return new Promise((resolve) => {
    const timer = setTimeout(() => resolve(false), ms);
    void ended.then((again) => {
      clearTimeout(timer);
      resolve(again);
    });
  });
}

/** FNV-1a, never 0 (which an empty place has). */
function hashOf(text: string, seed: number): number {
  let hash = seed;
  for (let i = 0; i < text.length; i++) hash = Math.imul(hash ^ text.charCodeAt(i), 16_777_619);
  return (hash | 1) >>> 0;
}

/** A hash's place in the table of refusals. Its lowest bit is always set (`hashOf`), so it takes no part. */
function placeOf(hash: number): number {
  return (hash >>> 1) % REFUSALS;
}

/**
 * Whether a host name is a machine's rather than a site's: an IP address (a pod's, a load balancer's health check) or
 * `localhost` (and `*.localhost`).
 */
export function isProbeHost(hostname: string): boolean {
  const name = hostname.toLowerCase().replace(/\.$/, "");
  if (name === "localhost" || name.endsWith(".localhost")) return true;
  if (name.startsWith("[") && name.endsWith("]")) return true;
  return /^\d{1,3}(\.\d{1,3}){3}$/.test(name);
}

/** Whether a URL is on an origin's host (its port too, where the origin names one; the scheme doesn't matter). */
function onOrigin(url: URL, origin: string): boolean {
  try {
    const parsed = new URL(origin);
    return parsed.hostname.toLowerCase() === url.hostname.toLowerCase() && (parsed.port === "" || parsed.port === url.port);
  } catch {
    return true;
  }
}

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

interface CachedPage {
  body: ArrayBuffer;
  status: number;
  headers: [string, string][];
  tags: string[];
  site: string | null;
  storedAt: number;
  /** When the page is too old: after the cache's ttl, or sooner for a page with a cache limit. */
  expiresAt: number;
  /** A page or component limited its cache: a hit says its `Age`, so another cache doesn't count from zero. */
  limited: boolean;
  path: string;
  /** Asked for with a query string that is part of its key. */
  queried: boolean;
  /** The origin the page named (`Aronia-Origin`): it is served on that host only. */
  origin: string | null;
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

/** The site a page belongs to, from its tags (`r:{site}:{locale}`, `l:{site}:…`, `s:{site}` or `x:{site}`). */
function siteOf(tags: readonly string[]): string | null {
  for (const tag of tags) {
    const parts = tag.split(":");
    if ((parts[0] === "r" || parts[0] === "l" || parts[0] === "s" || parts[0] === "x") && parts[1]) return parts[1];
  }
  return null;
}

/**
 * Applies the tag budget to a page's tags (docs/spec/06-api.md#caching): unchanged up to `max`, else `s:{site}` and
 * `x:{site}` for each site named by the tags' `r:`, `l:`, `s:` and `x:` tags or given in `sites` (the bound client's
 * site). Every publish that can change a site's content emits `x:{site}`, so a collapsed response is still purged.
 * A `max` below 1 is treated as 1, so a page still carries at least one tag a publish can purge.
 */
export function budgetTags(tags: readonly string[], sites: readonly string[] = [], max = 200): string[] {
  const limit = Math.max(1, max);
  // Most pages are under the limit with no repeats: keep their order without building a Set.
  if (tags.length <= limit && tags.length <= 64) {
    const distinct: string[] = [];
    let duplicate = false;
    for (const tag of tags) {
      if (distinct.includes(tag)) {
        duplicate = true;
        break;
      }
      distinct.push(tag);
    }
    if (!duplicate) return distinct;
  }
  const distinct = [...new Set(tags)];
  if (distinct.length <= limit) return distinct;
  const touched = new Set<string>();
  const add = (site: string | undefined) => {
    if (site) touched.add(site);
  };
  for (const site of sites) add(site);
  for (const tag of distinct) {
    const colon = tag.indexOf(":");
    if (colon <= 0) continue;
    const kind = tag.slice(0, colon);
    if (kind === "r" || kind === "l" || kind === "s" || kind === "x") {
      add(tag.slice(colon + 1).split(":")[0]);
    }
  }
  // With no site known, keep the first `limit` tags rather than an empty header: a publish naming one of them still
  // purges the page.
  if (touched.size === 0) return distinct.slice(0, limit);
  return [...touched].flatMap((site) => [`s:${site}`, `x:${site}`]);
}

const TRACKING = /^(utm_.*|gclid|fbclid|msclkid|mc_cid|mc_eid)$/i;

/** The default key: the path and its query string sorted, tracking parameters dropped (the host only through `Vary: Host`). */
export function defaultCacheKey(url: URL): string {
  if (url.search === "") return url.pathname;
  const params = [...url.searchParams].filter(([name]) => !TRACKING.test(name));
  if (params.length === 0) return url.pathname;
  params.sort(([a, av], [b, bv]) => (a < b ? -1 : a > b ? 1 : av < bv ? -1 : av > bv ? 1 : 0));
  const query = new URLSearchParams(params).toString();
  return query.length > 0 ? `${url.pathname}?${query}` : url.pathname;
}

/** Shared answer of `varyOf` for a response with no Vary header (never mutated). */
const NO_VARY: string[] = [];

/** The header names a response varies on (lower case), or null for `Vary: *`. */
function varyOf(response: Response): string[] | null {
  const header = response.headers.get("Vary");
  if (header === null || header.length === 0) return NO_VARY;
  const names = header.split(",").map((n) => n.trim().toLowerCase()).filter((n) => n.length > 0);
  if (names.includes("*")) return null;
  if (names.length <= 1) return names;
  return [...new Set(names)].sort();
}

/** Creates an in-memory page cache indexed by cache tag. */
export function createTagCache(options: TagCacheOptions = {}): TagCache {
  const ttl = options.ttlMs ?? 60 * 60 * 1000;
  const maxEntries = options.maxEntries ?? 1000;
  const maxBytes = options.maxBytes ?? 64 * 1024 * 1024;
  const maxVariants = options.maxVariantsPerPath ?? 8;
  const keyOf = options.key ?? defaultCacheKey;
  const tagHeader = options.tagHeader ?? "Cache-Tag";
  const maxTags = options.maxTags ?? 200;
  const now = options.now ?? Date.now;
  const pages = new Map<string, CachedPage>();
  const byTag = new Map<string, Set<string>>();
  const byPath = new Map<string, Set<string>>();
  /** The headers each base key's responses vary on, learnt from the last response kept for it. */
  const varyByKey = new Map<string, string[]>();
  let bytes = 0;

  /** Purges remembered while renders are under way: tag or site to the generation they were purged at. */
  const purgedTags = new Map<string, number>();
  const purgedSites = new Map<string, number>();
  let lastSitePurge = 0;
  let generation = 0;
  let oldestTicket = 0;
  let rendering = 0;

  /** A ticket for a page about to be rendered, before its first read. */
  function beginRender(): number {
    rendering++;
    return generation;
  }

  function endRender(): void {
    rendering--;
    if (rendering === 0) {
      // Nothing under way can store an older page; only renders that start later matter.
      purgedTags.clear();
      purgedSites.clear();
      lastSitePurge = 0;
      oldestTicket = generation;
    }
  }

  /** Notes a purge for the renders already under way; when the memory is full they are refused instead. */
  function rememberPurge(tags: readonly string[]): void {
    if (rendering === 0 || tags.length === 0) return;
    generation++;
    if (purgedTags.size + purgedSites.size + tags.length > MAX_PURGED) {
      purgedTags.clear();
      purgedSites.clear();
      lastSitePurge = 0;
      oldestTicket = generation;
    }
    for (const tag of tags) {
      if (purgedTags.size + purgedSites.size >= MAX_PURGED) break;
      if (tag.startsWith("s:")) {
        purgedSites.set(tag.slice(2), generation);
        lastSitePurge = generation;
      } else {
        purgedTags.set(tag, generation);
      }
    }
  }

  /** Whether one of the page's tags, or its site, was purged after its render's ticket. */
  function purgedSince(ticket: number, tags: readonly string[], site: string | null): boolean {
    if (ticket < oldestTicket) return true;
    // A page whose site isn't known is dropped by any s: purge, as purge() drops stored ones.
    if (site === null ? lastSitePurge > ticket : (purgedSites.get(site) ?? 0) > ticket) return true;
    for (const tag of tags) {
      if ((purgedTags.get(tag) ?? 0) > ticket) return true;
    }
    return false;
  }

  /** The renders others may wait for, by host and key; gone when they end. */
  const renders = new Map<string, Render>();
  const refused = new Uint32Array(REFUSALS);
  const seed = (Math.random() * 0x1_0000_0000) >>> 0;

  const isRefused = (flight: string): boolean => {
    const hash = hashOf(flight, seed);
    return refused[placeOf(hash)] === hash;
  };

  function unrefuse(flight: string): void {
    const hash = hashOf(flight, seed);
    if (refused[placeOf(hash)] === hash) refused[placeOf(hash)] = 0;
  }

  /** Makes this request's render the one others wait for. A render that has run too long gives up its place. */
  function lead(flight: string): Render {
    let resolve!: (again: boolean) => void;
    const render: Render = {
      since: now(),
      ended: new Promise<boolean>((r) => (resolve = r)),
      end: (again) => {
        if (renders.get(flight) === render) renders.delete(flight);
        if (!again) {
          const hash = hashOf(flight, seed);
          refused[placeOf(hash)] = hash;
        }
        resolve(again);
      },
    };
    renders.set(flight, render);
    return render;
  }

  function drop(key: string): void {
    const page = pages.get(key);
    if (!page) return;
    pages.delete(key);
    bytes -= page.body.byteLength;
    for (const tag of page.tags) {
      const keys = byTag.get(tag);
      keys?.delete(key);
      if (keys?.size === 0) byTag.delete(tag);
    }
    const variants = byPath.get(page.path);
    variants?.delete(key);
    if (variants?.size === 0) byPath.delete(page.path);
  }

  function keep(key: string, page: CachedPage): void {
    drop(key);
    while (pages.size > 0 && (pages.size >= maxEntries || bytes + page.body.byteLength > maxBytes)) {
      const oldest = pages.keys().next().value;
      if (oldest === undefined) break;
      drop(oldest);
    }
    pages.set(key, page);
    bytes += page.body.byteLength;
    for (const tag of page.tags) {
      let keys = byTag.get(tag);
      if (!keys) byTag.set(tag, (keys = new Set()));
      keys.add(key);
    }
    let variants = byPath.get(page.path);
    if (!variants) byPath.set(page.path, (variants = new Set()));
    variants.add(key);
  }

  /** The kept variant of a path that makes room for another: an expired one, else the one with a query used longest ago. */
  function leastWanted(variants: Iterable<string>): string | undefined {
    let queried: string | undefined;
    for (const key of variants) {
      const page = pages.get(key)!;
      if (now() >= page.expiresAt) return key;
      if (page.queried) queried ??= key;
    }
    return queried;
  }

  /** Whether another variant of the path may be kept, dropping kept ones until it fits. */
  function makeRoom(path: string): boolean {
    for (let variants = byPath.get(path); variants !== undefined && variants.size >= maxVariants; variants = byPath.get(path)) {
      const key = leastWanted(variants);
      if (key === undefined) return false;
      drop(key);
    }
    return maxVariants > 0;
  }

  function fullKey(base: string, names: readonly string[], request: Request): string {
    if (names.length === 0) return base;
    // The host is the URL's (a request built from a URL may carry no Host header).
    const value = (name: string) => (name === "host" ? new URL(request.url).host.toLowerCase() : (request.headers.get(name) ?? ""));
    return `${base}\n${names.map((name) => `${name}=${value(name)}`).join("\n")}`;
  }

  /** Hosts other than a page's origin that render its page rather than redirect, until when (bounded by clearing). */
  const sharedHosts = new Map<string, number>();

  const parseTags = (response: Response): string[] => {
    const value = response.headers.get(tagHeader);
    if (value === null || value.length === 0) return [];
    const tags: string[] = [];
    let start = -1;
    for (let i = 0; i <= value.length; i++) {
      const code = i < value.length ? value.charCodeAt(i) : 44; // a trailing comma at the end
      if (code === 44) {
        if (start !== -1) {
          const tag = value.slice(start, i).trim();
          if (tag.length > 0) tags.push(tag);
          start = -1;
        }
      } else if (start === -1 && code !== 32 && (code < 9 || code > 13)) {
        start = i;
      }
    }
    return tags;
  };

  /** Rewrites a response's tag header to the capped set (the body is kept as it is). */
  function withHeader(response: Response, full: readonly string[], capped: readonly string[]): Response {
    const value = capped.join(",");
    if ((response.headers.get(tagHeader) ?? "") === value) return response;
    const headers = new Headers(response.headers);
    if (capped.length > 0) headers.set(tagHeader, value);
    else headers.delete(tagHeader);
    return new Response(response.body, { status: response.status, statusText: response.statusText, headers });
  }

  /** The site a page belongs to for the tag budget: the response's site header, else the configured site. */
  function boundSite(request: Request, response?: Response): string | undefined {
    const fromResponse = response?.headers.get(SITE_HEADER)?.trim();
    if (fromResponse) return fromResponse;
    const site = typeof options.site === "function" ? options.site(request) : options.site;
    return site ?? undefined;
  }

  /** The full tags read from the render are indexed; the header sent and stored is capped. */
  function capped(response: Response, request: Request): Response {
    const full = parseTags(response);
    const site = boundSite(request, response);
    return withHeader(response, full, budgetTags(full, site ? [site] : [], maxTags));
  }

  /** A kept page's response, which moves it last in the eviction order (the Map keeps insertion order). */
  function serve(key: string, hit: CachedPage, head: boolean): Response {
    pages.delete(key);
    pages.set(key, hit);
    const variants = byPath.get(hit.path);
    variants?.delete(key);
    variants?.add(key);
    const headers = new Headers(hit.headers);
    headers.set("X-Aronia-Cache", "hit");
    if (hit.limited) headers.set("Age", String(Math.max(0, Math.floor((now() - hit.storedAt) / 1000))));
    return new Response(head ? null : hit.body, { status: hit.status, headers });
  }

  return {
    async handle(request, render, handleOptions) {
      const head = request.method === "HEAD";
      if ((request.method !== "GET" && !head) || options.bypass?.(request)) {
        return capped(await render(request), request);
      }
      const rawDeadline = handleOptions?.deadline ?? null;
      const deadline = rawDeadline === 0 ? null : rawDeadline;
      const url = new URL(request.url);
      const base = keyOf(url);
      const host = url.host.toLowerCase();
      let leading: Render | undefined;
      let flight = "";
      let until: number | undefined;
      let waited = 0;
      // The kept page, else another request's render of it to wait for, else this request renders.
      for (;;) {
        const key = fullKey(base, varyByKey.get(base) ?? [], request);
        const hit = pages.get(key);
        // A page of an origin, asked for on another host: rendered (an alias answers with its redirect), and the kept page
        // stays. A host that rendered the page itself (a proxy that rewrites Host, a host the CMS doesn't know) is
        // remembered for the ttl, so it is served from the cache from then on.
        if (hit && hit.origin !== null && !onOrigin(url, hit.origin) && !isProbeHost(url.hostname) && !((sharedHosts.get(host) ?? 0) > now())) {
          const response = await render(request);
          if (!head && response.status === 200) {
            if (sharedHosts.size >= MAX_SHARED_HOSTS) sharedHosts.clear();
            sharedHosts.set(host, now() + ttl);
          }
          return capped(response, request);
        }
        if (hit && now() < hit.expiresAt) return serve(key, hit, head);
        if (hit) drop(key);
        // With no ttl there is never a kept page to be answered with, so nothing to wait for.
        if (head || ttl <= 0) break;
        flight = `${host}\n${key}`;
        if (isRefused(flight)) break;
        const other = renders.get(flight);
        if (other === undefined || now() - other.since >= MAX_WAIT_MS) {
          leading = lead(flight);
          break;
        }
        // Renders that keep nothing would otherwise have those left take turns, one render after another.
        if (waited++ === MOST_RENDERS_WAITED) break;
        // The two seconds are for all of its waiting, not for each render; a page view's deadline can cut it shorter.
        until ??= deadline === null ? now() + MAX_WAIT_MS : Math.min(now() + MAX_WAIT_MS, deadline);
        if (!(await within(other.ended, until - now()))) break;
      }
      const ticket = head ? 0 : beginRender();
      /** Whether those who wait should look again: the page was kept, or may be another time. */
      let again = false;
      try {
        const response = await render(request);
        const fullTags = parseTags(response);
        const site = boundSite(request, response);
        const shippedTags = budgetTags(fullTags, site ? [site] : [], maxTags);
        // A HEAD's empty body must never stand in for the page.
        if (head) return withHeader(response, fullTags, shippedTags);
        const cacheControl = response.headers.get("Cache-Control") ?? "";
        const vary = varyOf(response);
        // A page with a limit is kept for the shortest of the ttl, the limit and what its Cache-Control states; other pages
        // for the ttl. A rewritten page from the cache comes with its Age, which counts against the limit too.
        const marked = response.headers.get(LIMITED_HEADER);
        const limited = marked !== null;
        const age = limited ? Number(response.headers.get("Age") ?? 0) || 0 : 0;
        const seconds = limited ? Math.min(Number(marked), cacheLifetimeSeconds(response.headers.get("Cache-Control")) ?? Number(marked)) - age : null;
        const keepMs = seconds === null ? ttl : Math.min(ttl, seconds * 1000);
        if (
          response.status !== 200 ||
          fullTags.length === 0 ||
          vary === null ||
          response.headers.has("Set-Cookie") ||
          /\b(private|no-store)\b/i.test(cacheControl) ||
          (limited && keepMs <= 0)
        ) {
          // The app's own 304 to a conditional request says nothing about whether the page can be kept.
          again = response.status === 304;
          return withHeader(response, fullTags, shippedTags);
        }
        const storeKey = fullKey(base, vary, request);
        const length = Number(response.headers.get("Content-Length") ?? "0");
        if (length > maxBytes / 4) {
          return withHeader(response, fullTags, shippedTags);
        }
        const body = await response.arrayBuffer();
        const fresh = new Headers(response.headers);
        fresh.set("X-Aronia-Cache", "miss");
        if (shippedTags.length > 0) fresh.set(tagHeader, shippedTags.join(","));
        else fresh.delete(tagHeader);
        // Both the full set (for precise purges) and the tags the response carries (so purge("x:{site}") drops it).
        const tags = [...new Set([...fullTags, ...shippedTags])];
        const pageSite = siteOf(fullTags) ?? siteOf(shippedTags);
        const stale = purgedSince(ticket, tags, pageSite);
        again = stale;
        // A visitor who left may have canceled something the page needed, and the app rendered on without it.
        const left = request.signal.aborted;
        if (body.byteLength <= maxBytes / 4 && !stale && !left && (pages.has(storeKey) || makeRoom(url.pathname))) {
          const stored = new Headers(response.headers);
          if (shippedTags.length > 0) stored.set(tagHeader, shippedTags.join(","));
          else stored.delete(tagHeader);
          const headers: [string, string][] = [];
          stored.forEach((value, name) => headers.push([name, value]));
          // Learnt vary lists are hints: forgetting them only costs a miss, so they are bounded by clearing.
          if (varyByKey.size >= maxEntries * 2) varyByKey.clear();
          varyByKey.set(base, vary);
          const storedAt = now() - age * 1000;
          keep(storeKey, {
            body,
            status: response.status,
            headers,
            tags,
            site: pageSite,
            storedAt,
            expiresAt: now() + keepMs,
            limited,
            path: url.pathname,
            queried: url.search.length > 1 && base !== keyOf(new URL(url.pathname, url)),
            origin: response.headers.get(ORIGIN_HEADER),
          });
          unrefuse(flight);
          unrefuse(`${host}\n${storeKey}`);
          again = true;
        }
        return new Response(body, { status: response.status, headers: fresh });
      } finally {
        if (!head) endRender();
        // However the render ended, one whose visitor left says nothing about the page: it is another's to try.
        leading?.end(again || request.signal.aborted);
      }
    },
    purge(tags) {
      rememberPurge(tags);
      const keys = new Set<string>();
      for (const tag of tags) {
        if (tag.startsWith("s:")) {
          const site = tag.slice(2);
          for (const [key, page] of pages) if (page.site === site || page.site === null) keys.add(key);
          continue;
        }
        for (const key of byTag.get(tag) ?? []) keys.add(key);
      }
      for (const key of keys) drop(key);
      return keys.size;
    },
    get size() {
      return pages.size;
    },
    get bytes() {
      return bytes;
    },
    clear() {
      if (rendering > 0) {
        generation++;
        oldestTicket = generation;
      }
      purgedTags.clear();
      purgedSites.clear();
      lastSitePurge = 0;
      pages.clear();
      byTag.clear();
      byPath.clear();
      varyByKey.clear();
      refused.fill(0);
      bytes = 0;
    },
  };
}
