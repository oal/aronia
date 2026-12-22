// The site's side of the optional statistics module (docs/spec/07-frontend.md#statistics, docs/plans/statistics.md): takes
// what the browser counted, sees which pages bots fetch, and sends both to the CMS in batches. Server code: the token is
// here, and goes nowhere but to the CMS. Nothing in it is waited for by a page, and nothing it does can fail one: a batch
// the CMS doesn't take in time is dropped.

import { ENTRY_HEADER, SITE_HEADER } from "./cache.js";

/** Where the browser posts what it counted, on the site's own origin. */
const COLLECT_PATH = "/__aronia/collect";
const CMS_PATH = "/api/authoring/v1/statistics/collect";

/** The most bytes of the browser's body, and of a batch's events to the CMS (which refuses a body over 262 144). */
const MAX_BODY = 4096;
const MAX_BATCH_BYTES = 262_000;
const MAX_BATCH = 100;
const MAX_WAITING = 1000;
const MAX_WAIT_MS = 10_000;
const TIMEOUT_MS = 2000;
const WARN_EVERY_MS = 10 * 60_000;
const REFUSED_PAUSE_MS = 5 * 60_000;

const MAX_HOST = 260;
const MAX_USER_AGENT = 512;
const MAX_PATH = 1024;

export interface StatisticsCollector {
  /** Answers `POST /__aronia/collect`, from the site's own pages only; null for any other path. */
  handle(request: Request, context: { publicUrl: URL; site: () => Promise<string | null>; preview: boolean }): Promise<Response | null>;
  /** After a page's response: counts a bot's fetch. Returns at once for anything but a page asked for by something automated. */
  page(request: Request, response: Response, context: { publicUrl: URL; site: string | null; preview: boolean }): void;
  /** Sends what is waiting (tests; a host shutting down). */
  flush(): Promise<void>;
}

const AUTOMATED = /(?<!cu)bot|crawl|spider|slurp|fetch|agent|-user|external|index|preview|archiver|compatible;|\+https?:/i;

/**
 * Whether a user agent says it is something automated: enough to send a fetch to the CMS, which decides which bot it was.
 * The same rule as `KnownBots.LooksAutomated` (`tests/fixtures/statistics/bots.json`).
 */
export function looksAutomated(userAgent: string | null): boolean {
  return userAgent !== null && AUTOMATED.test(userAgent);
}

type Check = (value: unknown) => boolean;
/** Half a surrogate pair: the CMS refuses a body with one, and would refuse the rest of its batch along with it. */
const HALF_PAIR = /\p{Surrogate}/u;
const text = (max: number): Check => (value) => typeof value === "string" && value.length > 0 && value.length <= max && !HALF_PAIR.test(value);
const orNull = (check: Check): Check => (value) => value === null || check(value);
const uuid: Check = (value) => typeof value === "string" && /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(value);
const locale: Check = (value) => typeof value === "string" && /^[a-z0-9-]{1,35}$/i.test(value);

/** The browser's events (docs/plans/statistics.md, item 1): every field is there, and nothing else. */
const BROWSER_EVENTS = new Map<unknown, Record<string, Check>>([
  ["view", { entry: uuid, locale, entrance: (value) => typeof value === "boolean", referrer: orNull(text(253)), source: orNull(text(100)) }],
  ["search", { term: text(200), locale, results: (value) => Number.isInteger(value) && (value as number) >= 0 && (value as number) <= 1_000_000, click: orNull(uuid) }],
  ["searchClick", { term: text(200), locale, entry: uuid }],
  ["missing", { path: (value) => text(MAX_PATH)(value) && (value as string).startsWith("/") }],
]);

/** The body as an event the CMS takes, or null for anything else. */
function browserEvent(body: string): Record<string, unknown> | null {
  let value: unknown;
  try {
    value = JSON.parse(body);
  } catch {
    return null;
  }
  if (typeof value !== "object" || value === null || Array.isArray(value)) return null;
  const { type, ...fields } = value as Record<string, unknown>;
  const checks = BROWSER_EVENTS.get(type);
  if (checks === undefined || Object.keys(fields).length !== Object.keys(checks).length) return null;
  return Object.entries(checks).every(([name, check]) => Object.hasOwn(fields, name) && check(fields[name])) ? { type, ...fields } : null;
}

/** Whether a post comes from the site's own pages: the browser says so, or names an origin on the request's own host. */
function sameOrigin(request: Request, publicUrl: URL): boolean {
  const site = request.headers.get("sec-fetch-site");
  if (site !== null) return site === "same-origin";
  try {
    return new URL(request.headers.get("origin") ?? "").host === publicUrl.host;
  } catch {
    return false;
  }
}

/** The body as text: "tooLarge" as soon as it is, null when it isn't UTF-8. */
async function readBody(request: Request): Promise<string | "tooLarge" | null> {
  if (Number(request.headers.get("content-length") ?? "0") > MAX_BODY) return "tooLarge";
  if (request.body === null) return "";
  const decoder = new TextDecoder("utf-8", { fatal: true });
  const reader = request.body.getReader();
  let read = 0;
  let body = "";
  try {
    for (;;) {
      const { done, value } = await reader.read();
      if (done) return body + decoder.decode();
      read += value.byteLength;
      if (read > MAX_BODY) {
        void reader.cancel().catch(() => {});
        return "tooLarge";
      }
      body += decoder.decode(value, { stream: true });
    }
  } catch {
    return null;
  }
}

const answer = (status: number, headers: Record<string, string> = {}): Response => new Response(null, { status, headers: { "Cache-Control": "no-store", ...headers } });

/** Resolves with `null` when the work fails or takes longer than the timeout. */
async function inTime<T>(work: Promise<T>): Promise<T | null> {
  let timer: ReturnType<typeof setTimeout> | undefined;
  try {
    return await Promise.race([work, new Promise<null>((resolve) => (timer = setTimeout(resolve, TIMEOUT_MS, null)))]);
  } catch {
    return null;
  } finally {
    clearTimeout(timer);
  }
}

/**
 * What an adapter counts with. `url` is the CMS's, `token` a service token with the scope `statistics:collect`: without
 * one nothing is kept or sent, and the browser is answered as if it were.
 */
export function createCollector(options: { url: () => string; token: () => string | undefined; fetch?: typeof fetch }): StatisticsCollector {
  /** Events as the JSON they are sent as, and when they came, oldest first. */
  let waiting: { json: string; at: number }[] = [];
  let timer: ReturnType<typeof setTimeout> | undefined;
  let sending: Promise<void> | null = null;
  /** Browser events whose site is still being asked for. */
  const locating = new Set<Promise<void>>();
  let pausedUntil = -Infinity;
  let warnedAt = -Infinity;

  // Waiting is measured on a clock that only goes forward: one set back an hour would keep everything for that hour.
  const now = (): number => performance.now();
  const token = (): string | undefined => options.token()?.trim() || undefined;
  const counting = (): boolean => token() !== undefined && now() >= pausedUntil;

  function add(event: Record<string, unknown>): void {
    if (waiting.length >= MAX_WAITING) return;
    waiting.push({ json: JSON.stringify(event), at: now() });
    sendWhenDue();
  }

  /** Starts sending when enough waits or the oldest has waited long enough; else sees to it that somebody looks again. */
  function sendWhenDue(): void {
    if (waiting.length === 0 || sending !== null) return;
    const left = waiting[0]!.at + MAX_WAIT_MS - now();
    if (waiting.length >= MAX_BATCH || left <= 0) {
      void send();
    } else if (timer === undefined) {
      timer = setTimeout(() => {
        timer = undefined;
        sendWhenDue();
      }, left);
      // Node: a timer that waits doesn't keep the process up.
      (timer as { unref?: () => void }).unref?.();
    }
  }

  /** Sends one batch; one at a time. What came meanwhile is sent when it is due. */
  function send(): Promise<void> {
    sending ??= sendBatch().finally(() => {
      sending = null;
      sendWhenDue();
    });
    return sending;
  }

  async function sendBatch(): Promise<void> {
    clearTimeout(timer);
    timer = undefined;
    // As many as fit: a character is at most three bytes in UTF-8.
    let bytes = 0;
    let count = 0;
    while (count < waiting.length && count < MAX_BATCH && (bytes += waiting[count]!.json.length * 3 + 1) <= MAX_BATCH_BYTES) count++;
    const batch = waiting.slice(0, Math.max(1, count));
    waiting = waiting.slice(batch.length);
    const secret = token();
    if (secret === undefined) return;
    let outcome: string;
    try {
      const request = (options.fetch ?? fetch)(new URL(CMS_PATH, options.url()), {
        method: "POST",
        headers: { Authorization: `Bearer ${secret}`, "Content-Type": "application/json" },
        body: `{"events":[${batch.map((event) => event.json).join(",")}]}`,
        // Never on to another address with the token.
        redirect: "manual",
        signal: AbortSignal.timeout(TIMEOUT_MS),
      });
      const response = await inTime(request);
      if (response?.status === 204) return;
      if (response !== null) void response.body?.cancel().catch(() => {});
      if (response?.status === 401 || response?.status === 403) {
        pausedUntil = now() + REFUSED_PAUSE_MS;
        waiting = [];
      }
      outcome = response === null ? "no answer" : `status ${response.status}`;
    } catch {
      outcome = "no answer";
    }
    // Without the error: a runtime's may quote the header the token is in.
    if (now() - warnedAt >= WARN_EVERY_MS) {
      warnedAt = now();
      console.warn(`Aronia: the CMS didn't take the statistics it was sent (${outcome}), so they weren't counted. Pages aren't affected.`);
    }
  }

  /** Keeps a browser's event once its site is known, without the browser waiting for that. */
  function locate(event: Record<string, unknown>, host: string, site: () => Promise<string | null>): void {
    if (host.length > MAX_HOST || locating.size + waiting.length >= MAX_WAITING) return;
    const located = inTime(Promise.resolve().then(site)).then((id) => {
      locating.delete(located);
      if (counting()) add({ ...event, site: id, host });
    });
    locating.add(located);
  }

  return {
    async handle(request, { publicUrl, site, preview }) {
      if (publicUrl.pathname !== COLLECT_PATH) return null;
      if (request.method !== "POST") return answer(405, { Allow: "POST" });
      if (!sameOrigin(request, publicUrl)) return answer(403);
      if ((request.headers.get("content-type") ?? "").split(";")[0]!.trim().toLowerCase() !== "application/json") return answer(415);
      const body = await readBody(request);
      if (body === "tooLarge") return answer(413);
      const event = body === null ? null : browserEvent(body);
      if (event === null) return answer(400);
      if (!preview && counting() && !looksAutomated(request.headers.get("user-agent"))) locate(event, publicUrl.host, site);
      return answer(204);
    },

    page(request, response, { publicUrl, site, preview }) {
      try {
        const userAgent = request.headers.get("user-agent");
        if (!looksAutomated(userAgent) || request.method !== "GET" || preview || !counting()) return;
        if (/\bprefetch\b/i.test(`${request.headers.get("sec-purpose") ?? ""} ${request.headers.get("purpose") ?? ""}`)) return;
        const html = /^text\/html\b/i.test(response.headers.get("content-type") ?? "");
        let page: { entry: string; locale: string } | { path: string };
        if ((response.status === 200 && html) || response.status === 304) {
          const [entry, locale] = (response.headers.get(ENTRY_HEADER) ?? "").split(";");
          if (!entry || !locale) return;
          page = { entry, locale };
        } else if (response.status === 404 && html && publicUrl.pathname.length <= MAX_PATH) {
          page = { path: publicUrl.pathname };
        } else {
          return;
        }
        if (publicUrl.host.length > MAX_HOST) return;
        add({ type: "fetch", site: response.headers.get(SITE_HEADER)?.trim() || site, host: publicUrl.host, userAgent: userAgent!.slice(0, MAX_USER_AGENT), ...page });
      } catch {
        // Not counted.
      }
    },

    async flush() {
      await Promise.all(locating);
      // What is on its way, then everything that waits.
      while (sending !== null || waiting.length > 0) await send();
    },
  };
}
