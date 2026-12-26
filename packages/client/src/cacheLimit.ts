// The page cache limit (docs/spec/07-frontend.md#cache-limits): a page or component says how long its page may
// be kept, and the shortest limit on the page wins. The rule is written in Aronia.Razor too (CacheLimit in
// src/Aronia.Razor/CacheLimit.cs); both run tests/fixtures/cache/cases.json.

import { isDevelopment } from "./env.js";

/**
 * The response header an adapter marks a limited page with, its value the limit in seconds: the page cache keeps the
 * page no longer than that, nor than its `Cache-Control` says. The adapters take it off the answer.
 */
export const LIMITED_HEADER = "Aronia-Limited";

/** The response header a development answer carries when a page or component limited its cache. */
export const PAGE_CACHE_LIMIT_HEADER = "X-Aronia-Cache-Limit";

/** The largest limit, in seconds, written into Cache-Control: the largest signed 32-bit integer. */
export const MAX_CACHE_LIMIT_SECONDS = 2_147_483_647;

/**
 * Checks a page cache limit and returns it in whole seconds, rounded down and capped at MAX_CACHE_LIMIT_SECONDS. Zero,
 * a negative number and anything under a second are 0, which keeps the page out of caches: a limit computed from "until
 * the next event" gets there by itself. NaN and infinity are refused.
 */
export function checkCacheLimit(seconds: number): number {
  if (typeof seconds !== "number" || !Number.isFinite(seconds)) {
    throw new RangeError(`cacheAtMost takes a finite number of seconds; it is ${String(seconds)}.`);
  }
  return seconds < 1 ? 0 : Math.min(Math.floor(seconds), MAX_CACHE_LIMIT_SECONDS);
}

interface Directive {
  name: string;
  value: string | null;
  /** The directive as written, which is what goes back when it isn't capped. */
  text: string;
}

const digits = /^\d+$/;

function parse(cacheControl: string): Directive[] {
  const directives: Directive[] = [];
  for (const part of cacheControl.split(",")) {
    const text = part.trim();
    if (text.length === 0) continue;
    const equals = text.indexOf("=");
    if (equals < 0) {
      directives.push({ name: text.toLowerCase(), value: null, text });
      continue;
    }
    let value = text.slice(equals + 1).trim();
    if (value.length >= 2 && value.startsWith('"') && value.endsWith('"')) value = value.slice(1, -1);
    directives.push({ name: text.slice(0, equals).trim().toLowerCase(), value, text });
  }
  return directives;
}

function numberOf(value: string | null): number | null {
  return value !== null && digits.test(value) ? Number(value) : null;
}

function isUnshared(directives: readonly Directive[]): boolean {
  // A `private` that names headers keeps only those from shared caches.
  return directives.some((d) => (d.name === "private" && d.value === null) || d.name === "no-store");
}

function rewrite(directive: Directive, value: number): void {
  directive.value = String(value);
  directive.text = `${directive.text.slice(0, directive.text.indexOf("=")).trim()}=${value}`;
}

/**
 * The shared fresh lifetime a `Cache-Control` states, in seconds: `s-maxage`, else a `max-age` above zero (`max-age=0`
 * alone speaks to browsers, which ask again, and says nothing about how long the page cache keeps a page). Null when it
 * states none or is private or no-store; 0 for `no-cache` or `s-maxage=0`.
 */
export function cacheLifetimeSeconds(cacheControl: string | null | undefined): number | null {
  if (cacheControl === null || cacheControl === undefined || cacheControl.trim().length === 0) return null;
  const directives = parse(cacheControl);
  if (isUnshared(directives)) return null;
  if (directives.some((d) => d.name === "no-cache")) return 0;
  const shared = directives.find((d) => d.name === "s-maxage");
  const fallback = directives.find((d) => d.name === "max-age");
  if (shared) return numberOf(shared.value);
  return numberOf(fallback?.value ?? null) || null;
}

/**
 * Applies a page cache limit to a `Cache-Control` value: the shortest freshness wins, and `stale-while-revalidate`
 * and `stale-if-error` never reach past the limit. Without a limit the original string comes back unchanged. `private`
 * and `no-store` win over the limit. A limit under a second is `no-store` (`private, no-store` where it was private).
 */
export function applyCacheLimit(cacheControl: string, limitSeconds: number | null | undefined): string {
  if (limitSeconds === null || limitSeconds === undefined) return cacheControl;
  const limit = checkCacheLimit(limitSeconds);
  const directives = parse(cacheControl);
  if (limit === 0) {
    if (directives.some((d) => d.name === "no-store")) return cacheControl;
    return isUnshared(directives) ? "private, no-store" : "no-store";
  }
  if (isUnshared(directives)) return cacheControl;
  let changed = false;
  let sharedFresh: number | null = null;
  let fallbackFresh: number | null = null;
  let hasFresh = false;
  for (const directive of directives) {
    const value = numberOf(directive.value);
    if (directive.name === "max-age" && value !== null) {
      hasFresh = true;
      const capped = Math.min(value, limit);
      if (capped !== value) {
        rewrite(directive, capped);
        changed = true;
      }
      fallbackFresh = capped;
    } else if (directive.name === "s-maxage" && value !== null) {
      hasFresh = true;
      const capped = Math.min(value, limit);
      if (capped !== value) {
        rewrite(directive, capped);
        changed = true;
      }
      sharedFresh = capped;
    }
  }
  if (!hasFresh) {
    directives.push({ name: "s-maxage", value: String(limit), text: `s-maxage=${limit}` });
    changed = true;
    sharedFresh = limit;
  }
  const fresh = sharedFresh ?? fallbackFresh ?? 0;
  for (const directive of directives) {
    if (directive.name !== "stale-while-revalidate" && directive.name !== "stale-if-error") continue;
    const value = numberOf(directive.value);
    if (value === null) continue;
    const capped = Math.min(value, Math.max(0, limit - fresh));
    if (capped !== value) {
      rewrite(directive, capped);
      changed = true;
    }
  }
  if (!changed) return cacheControl;
  return directives.map((d) => d.text).join(", ");
}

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

/** A frame of this package or an adapter: not who set the limit. */
const ownFrame = /(?:@aronia-cms\/|packages\/)(?:client|astro|tanstack-start)\/(?:dist|src)\/|cacheLimit\.|node:internal/;

/** The first frame outside Aronia and Node, as a short file name for development tracing. */
function callerLabel(): string {
  for (const line of (new Error().stack ?? "").split("\n").slice(1)) {
    if (ownFrame.test(line)) continue;
    const match = /\(?((?:file:\/\/)?[^()\s]+):\d+:\d+\)?$/.exec(line.trim());
    if (!match) continue;
    const parts = match[1]!.replace(/^file:\/\//, "").split(/[\\/]/).filter((part) => part.length > 0);
    if (parts.length > 0) return parts.slice(-2).join("/");
  }
  return "the page";
}

/** Creates the limit state of one page view. */
export function createPageCacheLimit(options: PageCacheLimitOptions = {}): PageCacheLimit {
  const development = options.development ?? isDevelopment();
  let seconds: number | null = null;
  let setBy: string[] = [];
  let closed = false;
  let warned = false;
  let age = 0;
  const describe = (): string | null => (seconds === null ? null : `${seconds}; set by ${setBy.join(", ")}`);
  const apply = (cacheControl: string): string => (seconds === null ? cacheControl : applyCacheLimit(cacheControl, seconds));
  return {
    get seconds() {
      return seconds;
    },
    atMost(limit: number, by?: string) {
      const whole = checkCacheLimit(limit);
      if (closed) {
        const message = `cacheAtMost(${String(limit)}) was called after the response headers were sent, so it can't change them. Set the limit in the page's template, frontmatter or server function, before the response starts.`;
        if (development) throw new Error(message);
        if (!warned) (globalThis as { console?: { warn(...data: unknown[]): void } }).console?.warn(`Aronia: ${message}`);
        warned = true;
        return;
      }
      // Printable ASCII only: it goes into a header.
      const name = development ? (by ?? callerLabel()).replace(/[^ -~]/g, "?") : "";
      if (seconds === null || whole < seconds) {
        seconds = whole;
        setBy = [name];
      } else if (whole === seconds && !setBy.includes(name)) {
        setBy.push(name);
      }
    },
    include(response: Response) {
      const marked = response.headers.get(LIMITED_HEADER);
      if (marked === null) return;
      this.atMost(Number(marked), "the rewritten page");
      age = Math.max(age, Number(response.headers.get("Age") ?? 0) || 0);
    },
    apply,
    applyTo(response: Response): Response {
      if (seconds === null) return response;
      const headers = new Headers(response.headers);
      const own = headers.get("Cache-Control");
      if (own !== null) headers.set("Cache-Control", apply(own));
      else if (seconds === 0) headers.set("Cache-Control", "no-store");
      headers.set(LIMITED_HEADER, String(seconds));
      if (age > 0) headers.set("Age", String(Math.max(age, Number(headers.get("Age") ?? 0) || 0)));
      if (development) headers.set(PAGE_CACHE_LIMIT_HEADER, describe()!);
      return new Response(response.body, { status: response.status, statusText: response.statusText, headers });
    },
    close() {
      closed = true;
    },
    describe,
  };
}
