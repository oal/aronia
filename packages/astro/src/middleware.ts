// The middleware (docs/spec/07-frontend.md#per-framework): what the TanStack Start adapter's aroniaHandler and
// withRequest do, as Astro middleware. It mounts the preview routes and the revalidate endpoint, keeps a page cache that
// a publish purges by tag, and for every other on-demand request binds the client to the request (the preview token,
// a tag collector) in Astro.locals.aronia and sets the response's Cache-Tag and Cache-Control from what was read.

import type { MiddlewareHandler } from "astro";
import {
  DEFAULT_DEADLINE_MS,
  ENTRY_HEADER,
  LIMITED_HEADER,
  ORIGIN_HEADER,
  SITE_HEADER,
  budgetTags,
  checkedFrameAncestors,
  createPageCacheLimit,
  createRevalidateHandler,
  createTagCache,
  createTagCollector,
  forgetReads,
  isAroniaError,
  isDevelopment,
  isProbeHost,
  localImages,
  secureHeaders,
  uncachedError,
  withImagesFrom,
  type AroniaClient,
  type AroniaError,
  type PageCacheLimit,
  type SchemaShape,
  type SiteOf,
  type TagCache,
  type Visitor,
} from "@aronia-cms/client";
import { createCollector } from "@aronia-cms/client/collector";
import { handlePreviewRequest, PREVIEW_SLOT_HEADER, previewSessionOfRequest, previewTokenOfRequest, previewWantsStega, requestedPreviewSlot, siteOfRequest, withMarksInTextOnly } from "@aronia-cms/preview";
import {
  createFormEndpoint,
  FORM_ENDPOINT,
  type FormMessages,
  type FormMessagesInput,
  type FormPost,
} from "@aronia-cms/forms";
import { bypassesPageCacheForForm, currentFormPost, currentFormRequest, formStateOf, withFormRequestScope } from "@aronia-cms/forms/server";
import { isGone, setAronia } from "./locals.js";

/** The forms part of the middleware: `POST /__aronia/form` and the post a page draws again. */
export interface FormsMiddlewareOptions {
  /**
   * The site a form is submitted to. Default: the middleware's `site` option, else `main`. In preview the session's
   * site is used.
   */
  site?: string | ((request: Request, previewToken: string | null) => string | Promise<string>);
  /** The service token with the scope `forms:submit`. Default: `ARONIA_FORMS_TOKEN` from the environment. */
  token?: string | (() => string | undefined);
  /** The most the site waits for the CMS, in milliseconds. Default and maximum 10 000. */
  timeoutMs?: number;
  /** Extra visitor messages by locale, or a function giving the messages for a locale. */
  messages?: FormMessagesInput | ((locale: string) => FormMessages);
  /** The address the endpoint is mounted at. Default `/__aronia/form`. */
  path?: string;
}

export interface AroniaMiddlewareOptions {
  /** The CMS's base URL, for the preview check and the preview stream. Default: the client's own. */
  baseUrl?: string;
  /**
   * The site to read, by id, for an app that serves several (docs/spec/07-frontend.md#which-site-and-locale). Without it
   * the client's own site is read (`createClient`'s `site`, or the schema's only one); on a schema with several sites,
   * the host's only served site, else the preview token's site in preview, else the site the request's host name is
   * an origin (or an alias) of. A prerendered page reads this site, else the client's own.
   */
  site?: string;
  /** The revalidate webhook's secret (`whsec_…`). Default `ARONIA_REVALIDATE_SECRET`; without one the endpoint answers 404. */
  revalidateSecret?: string;
  /**
   * The page cache. Default: one in memory when revalidation is configured (a revalidate secret), so a publish purges
   * it; none without one, since nothing would tell it what changed, and none in development (`isDevelopment()`: a dev
   * server; Vitest counts, since `import.meta.env.DEV` is true there), where a changed template must show on the next
   * request. `null` turns it off (a CDN caches instead); a cache passed here is used in development too.
   */
  cache?: TagCache | null;
  /** Purges elsewhere too, after the page cache: a CDN's purge-by-tag API (Cloudflare, Fastly, Netlify, …). */
  purge?: (tags: readonly string[]) => void | Promise<void>;
  /** Where the preview routes are mounted. Default `/__aronia/preview`. */
  previewPath?: string;
  /** Where the revalidate endpoint is mounted. Default `/__aronia/revalidate`. */
  revalidatePath?: string;
  /**
   * The site's own public origins (`https://www.example.com`), for a server behind a proxy whose request URL is an
   * internal address (docs/spec/07-frontend.md#entering-preview, docs/spec/14-forms.md). The preview entry and
   * `POST /__aronia/form` accept these origins in their same-origin checks; `X-Forwarded-Host` is never trusted.
   */
  publicOrigins?: readonly string[];
  /** Mark the preview cookie Secure. Default true (browsers treat http://localhost as secure). */
  secureCookie?: boolean;
  /** The response header that carries cache tags. Default `Cache-Tag`. */
  tagHeader?: string;
  /** The most tags a page's header carries before they collapse to `s:{site}` and `x:{site}`. Default 200. */
  maxTags?: number;
  /** `Cache-Control` for published pages. Default `public, max-age=0, s-maxage=31536000, stale-while-revalidate=60`: a CDN (or the page cache) keeps them until a publish purges them. */
  cacheControl?: string;
  /**
   * Stream HTML as Astro renders it instead of reading it whole first. Off by default: a page is read whole so the reads
   * of components rendered after its frontmatter (Astro streams those) still reach its Cache-Tag; with it on, only reads
   * made before the response starts (the page's frontmatter) tag it.
   */
  stream?: boolean;
  /** A fetch implementation for the preview check and stream. Defaults to the global `fetch`. */
  fetch?: typeof fetch;
  /**
   * Stega marks in the admin's preview pane (docs/spec/07-frontend.md#stega): reads ask for them while the session has
   * a confirmed admin origin, so the overlay maps text to its fields without `editable()`. `false` for a front end that
   * can't take marked strings. Default true. A page read whole (without `stream`) keeps its marks in its text and in
   * `alt`, `title` and `aria-label` only: they are taken out of the head, other attributes, scripts and styles, so a
   * template that writes a marked value there itself breaks nothing; islands (`astro-island`) are left as rendered.
   */
  stega?: boolean;
  /**
   * The signed-in visitor a request reads for (docs/spec/07-frontend.md#members-only-content): their visibility groups
   * from the app's own sign-in (a session cookie it checks), never from a request header; `null` or `undefined` for a
   * visitor who isn't signed in, who then reads public content only (the read token's groups aren't used for them). The
   * client needs a read token holding the groups. A signed-in visitor's requests skip the page cache and are `private`.
   * Without the hook every request reads as a visitor who isn't signed in, as every prerendered page does.
   */
  visitor?: (context: Parameters<MiddlewareHandler>[0]) => Visitor | null | undefined | Promise<Visitor | null | undefined>;
  /**
   * The statistics module's part (docs/spec/07-frontend.md#statistics): `/__aronia/collect`, which `AroniaStatistics.astro`
   * and `SearchStatistics.astro` post to, and the count of what bots fetch, sent to the CMS with
   * `ARONIA_STATISTICS_TOKEN` (without it nothing is counted). `false` leaves both out. Default true.
   */
  statistics?: boolean;
  /**
   * Forms (docs/spec/14-forms.md): mounts `POST /__aronia/form`, which checks the post comes from the site, sends it
   * to the CMS and answers JSON for a fetch or a 303 or the posted page again for a plain form post. The visitor's
   * address is Astro's `clientAddress`, never a request header. Without it, the site has no forms endpoint.
   */
  forms?: FormsMiddlewareOptions;
  /**
   * Who may show the site in a frame beside the site itself, a list of CSP sources: `["https://partner.example.com"]`. With or without
   * the full policy (`contentSecurity` of the integration, `@aronia-cms/astro/integration`). The admin's preview pane needs nothing here. A
   * `frame-ancestors` of the app's own wins over this. With `contentSecurity` one page says it in its frontmatter,
   * `Astro.csp?.insertDirective("frame-ancestors 'none'")`, since Astro then writes its policy over one in `Astro.response.headers`;
   * without it, that header is the way. An endpoint's `Response`, or a middleware after this one in a `sequence`, may set the header in both.
   */
  frameAncestors?: readonly string[];
  /**
   * The most a page view may take, in milliseconds, from the request to its answer: every read the page makes (its
   * site, its resolve, the page's own reads, and the error page Astro renders for it), with every attempt and retry,
   * shares it. When it runs out, reads fail with a `DeadlineError` (`unavailable`/`deadline`), late reads fail at once,
   * and the error page gets only what is left. Default 10 000 (`DEFAULT_DEADLINE_MS`); 0 turns it off.
   * Prerendered pages (static builds), preview's routes and stream, statistics and change feeds aren't page views and
   * aren't limited by it. It covers the site's own endpoints that read through `Astro.locals.aronia.client` too:
   * `Astro.locals.aronia.client.withDeadline(null)` gives one without the limit there. In development the limit covers
   * a cold start's first compile as well; raise it if needed.
   */
  deadlineMs?: number;
}

const PUBLIC = "public, max-age=0, s-maxage=31536000, stale-while-revalidate=60";

/** Statuses whose responses come from published content and are purged by tag: a page, a redirect, a not-found or gone. */
function cacheableStatus(status: number): boolean {
  return status === 200 || status === 203 || status === 204 || (status >= 300 && status <= 308) || status === 404 || status === 410;
}

/** Environment variables where the runtime has them (Node, Bun, Deno's Node compatibility), none on others. */
function env(name: string): string | undefined {
  return (globalThis as { process?: { env: Record<string, string | undefined> } }).process?.env[name];
}

/** Splits a `Cache-Tag` value into its tags. */
function tagsOf(value: string | null): string[] {
  return (value ?? "").split(",").map((t) => t.trim()).filter((t) => t.length > 0);
}

/** A response that must never be cached, whatever the page's own headers said. */
function withNoStore(response: Response): Response {
  const headers = new Headers(response.headers);
  headers.set("Cache-Control", "no-store");
  return new Response(response.body, { status: response.status, statusText: response.statusText, headers });
}

/** What a plain form post found out, for the page it draws again. */
interface RequestMemo {
  visitor?: Promise<Visitor | null>;
  preview?: Promise<Awaited<ReturnType<typeof previewSessionOfRequest>>>;
}

/** A response without any cache tag header: what a form's state depends on is never tagged. */
function withoutTagHeaders(response: Response, tagHeader: string): Response {
  if (!response.headers.has(tagHeader) && !response.headers.has("Cache-Tag")) return response;
  const headers = new Headers(response.headers);
  headers.delete(tagHeader);
  headers.delete("Cache-Tag");
  return new Response(response.body, { status: response.status, statusText: response.statusText, headers });
}

/** The same request at the site's public URL, with its body still unread (for the form endpoint's origin check). */
function requestWithUrl(request: Request, url: URL): Request {
  if (request.url === url.href) return request;
  const init = {
    method: request.method,
    headers: request.headers,
    body: request.body,
    duplex: "half",
    signal: request.signal,
  } as RequestInit & { duplex: "half" };
  return new Request(url, init);
}

/**
 * The inner GET for a form's page drawn again: the visitor's cookies and headers, no body, the posted page's address
 * and the original request's signal. The preview slot the post was sent in is carried in its header, as the frame
 * named it in its Referer or the form's address.
 */
function formPageRequest(request: Request, pageUrl: URL): Request {
  const headers = new Headers();
  for (const [name, value] of request.headers) {
    const lower = name.toLowerCase();
    if (lower === "content-type" || lower === "content-length" || lower === "origin" || lower === "host"
      || lower === "referer" || lower === "accept-encoding" || (lower.startsWith("sec-fetch-") && lower !== "sec-fetch-dest")) continue;
    headers.set(name, value);
  }
  headers.set("accept", "text/html,application/xhtml+xml");
  const slot = requestedPreviewSlot(request);
  if (slot !== null) headers.set(PREVIEW_SLOT_HEADER, slot);
  return new Request(pageUrl, { method: "GET", headers, signal: request.signal });
}

/** The parts of a served site (`GET /sites`) the probe-Host lookup reads: its configured origins. */
interface OriginSite {
  readonly origin: string | null;
  readonly origins?: Readonly<Record<string, string>>;
}

function originsOf(sites: readonly OriginSite[]): readonly string[] {
  const origins = new Set<string>();
  for (const site of sites) {
    if (typeof site.origin === "string" && site.origin.length > 0) origins.add(site.origin);
    for (const origin of Object.values(site.origins ?? {})) {
      if (typeof origin === "string" && origin.length > 0) origins.add(origin);
    }
  }
  return [...origins];
}

/**
 * Whether the `Host` header is `origin`: host and port exactly, an origin without a port using its scheme's default
 * port (`80` or `443`). For a probe host, the origin's scheme decides the default, not Astro's internal URL's scheme.
 */
function matchesProbeOrigin(origin: string, host: string): boolean {
  let parsed: URL;
  let target: URL;
  try {
    parsed = new URL(origin);
    target = new URL(`${parsed.protocol}//${host}`);
  } catch {
    return false;
  }
  if (parsed.hostname.toLowerCase() !== target.hostname.toLowerCase()) return false;
  const fallback = parsed.protocol === "https:" ? "443" : parsed.protocol === "http:" ? "80" : "";
  return (parsed.port || fallback) === (target.port || fallback);
}

/**
 * Whether an error is Astro refusing to rewrite an on-demand route to a prerendered page: a named one with output "server",
 * a plain Error with output "static" (test/gone.test.ts runs a real build, and fails if Astro changes it).
 */
function isPrerenderedRefusal(error: unknown): boolean {
  return error instanceof Error && (error.name === "ForbiddenRewrite" || error.message.startsWith("Unexpectedly unable to find a component instance"));
}

/** The longest a JavaScript timer (and so a deadline) can be set for: 2^31 - 1 ms, about 24.8 days. */
const MAX_TIMER_MS = 2_147_483_647;

/**
 * The Aronia middleware: export it from `src/middleware.ts` (`export const onRequest = aroniaMiddleware(cms);`, or in a
 * `sequence`). For a prerendered page (a static build) it only binds the client, as a visitor who isn't signed in, since
 * there is no request to read.
 *
 * - `GET /__aronia/preview?path=…` (the bootstrap page), `POST /__aronia/preview` (checks the token with the CMS and sets
 *   the HttpOnly cookie), `/__aronia/preview/exit` and `/__aronia/preview/stream` (the SSE bridge) come from
 *   `@aronia-cms/preview`; `POST /__aronia/revalidate` verifies the signed webhook and purges the page cache (and `purge`).
 *   Astro's own origin check (`security.checkOrigin`) runs before middleware, so a form post to enter preview must come
 *   from the site's origin, as the bootstrap page's does.
 * - `POST /__aronia/collect` takes what the page's statistics components count (`statistics`).
 * - Everything else: `Astro.locals.aronia` gets the client bound to the request's preview token (checked with the CMS)
 *   and a tag collector; a response that read from the CMS gets `Cache-Tag` (failed reads included, so a 404 is purged
 *   when the page appears) and `Cache-Control` (`private, no-store` in preview, which is set on every response then;
 *   a `private` or `no-store` the page set itself wins); a path gone for good (410) that `resolvePage` marked is rendered
 *   with `404.astro` and status 410, or with a short plain HTML body when `404.astro` is prerendered (Astro can't
 *   rewrite an on-demand route to it); a response that read nothing is left as it is.
 * - Outside preview, GET responses go through the page cache: kept while they are 200, tagged, public and set no cookie,
 *   and purged by tag on publish (`s:{site}` the whole site); `X-Aronia-Cache` says hit or miss.
 */
export function aroniaMiddleware<S extends SchemaShape>(cms: AroniaClient<S>, options: AroniaMiddlewareOptions = {}): MiddlewareHandler {
  const configuredSecret = () => options.revalidateSecret ?? env("ARONIA_REVALIDATE_SECRET");
  const deadlineMs = options.deadlineMs ?? DEFAULT_DEADLINE_MS;
  if (!Number.isFinite(deadlineMs) || deadlineMs < 0) {
    throw new TypeError(`deadlineMs must be a number of milliseconds, 0 or more; it is ${String(deadlineMs)}.`);
  }
  const maxTags = options.maxTags ?? 200;
  const tagHeader = options.tagHeader ?? "Cache-Tag";
  /** Each request's resolved site, so the page cache caps with the same bound site the response was read for. */
  const requestSites = new WeakMap<Request, string>();
  /**
   * Each request's one page-view deadline, shared by every pass of the middleware for it: Astro renders the error page
   * with the same Request, and its reads get only what is left of the limit.
   */
  const requestDeadlines = new WeakMap<Request, number>();
  /**
   * Each request's page cache limit, shared by its passes (the 404 page is a second pass for the same Request): the
   * shortest limit anyone in the page's frontmatter or components sets wins.
   */
  const requestLimits = new WeakMap<Request, PageCacheLimit>();
  /** The limit of the pass that is rendering, by `locals`: `Astro.rewrite` runs a pass inside it, with the same `locals` and a new Request. */
  const rendering = new WeakMap<object, PageCacheLimit>();
  const limitOf = (request: Request): PageCacheLimit => {
    let limit = requestLimits.get(request);
    if (limit === undefined) requestLimits.set(request, (limit = createPageCacheLimit()));
    return limit;
  };
  const cache = options.cache === undefined
    ? (configuredSecret() && !isDevelopment()
      ? createTagCache({
        maxTags,
        tagHeader,
        site: (request) => requestSites.get(request) ?? options.site ?? cms.siteId ?? undefined,
      })
      : null)
    : options.cache;
  // The cache is off by default without a revalidate secret, outside development: say so once, at the first request, so a
  // deployment that forgot the secret doesn't look healthy while rendering every request. `cache: null` silences it.
  const warnedDefaultOff = options.cache === undefined && cache === null && !isDevelopment();
  let warnedNoCache = false;
  const revalidatePath = options.revalidatePath ?? "/__aronia/revalidate";
  /** Caps a response's tag header on the way out (the page cache has already capped a kept page), drops the site and entry headers, and takes an error out of shared caches. */
  const capped = (rendered: Response, site: string | null): Response => {
    const response = uncachedError(rendered);
    const bound = response.headers.get(SITE_HEADER)?.trim() || site;
    const value = response.headers.get(tagHeader);
    const tags = tagsOf(value);
    const cappedTags = value === null ? [] : budgetTags(tags, bound ? [bound] : [], maxTags);
    const header = cappedTags.join(",");
    const internal = response.headers.has(SITE_HEADER) || response.headers.has(ENTRY_HEADER) || response.headers.has(LIMITED_HEADER);
    if ((value === null || header === value) && !internal) return response;
    const headers = new Headers(response.headers);
    if (value !== null) {
      if (cappedTags.length > 0) headers.set(tagHeader, header);
      else headers.delete(tagHeader);
    }
    headers.delete(SITE_HEADER);
    headers.delete(ENTRY_HEADER);
    headers.delete(LIMITED_HEADER);
    return new Response(response.body, { status: response.status, statusText: response.statusText, headers });
  };
  const baseUrl = options.baseUrl ?? cms.baseUrl;
  const frameAncestors = checkedFrameAncestors(options.frameAncestors);
  /** The protective headers, on every answer to a page's request: they depend on the request, and the page may come from the cache. */
  const secured = (rendered: Response, url: URL, adminOrigin: string | null): Response => {
    const headers = new Headers(rendered.headers);
    const policy = headers.get("Content-Security-Policy");
    const local = policy === null ? null : localImages(url, baseUrl);
    if (policy !== null && local !== null) headers.set("Content-Security-Policy", withImagesFrom(policy, local));
    secureHeaders(headers, { frameAncestors, adminOrigin });
    return new Response(rendered.body, { status: rendered.status, statusText: rendered.statusText, headers });
  };
  let revalidate: ((request: Request) => Promise<Response>) | null = null;
  let revalidateSecret: string | undefined;
  const collector = options.statistics === false ? null : createCollector({
    url: () => baseUrl,
    token: () => env("ARONIA_STATISTICS_TOKEN"),
    ...(options.fetch ? { fetch: options.fetch } : {}),
  });
  /** Each POST /__aronia/form's Astro context, for its visitor address. */
  const formContexts = new WeakMap<Request, Parameters<MiddlewareHandler>[0]>();
  /** Each POST /__aronia/form's visitor reader, from the request's own sign-in. */
  const formVisitors = new WeakMap<Request, () => Promise<Visitor | null>>();
  /** Each POST /__aronia/form's preview check, shared with the page drawn again. */
  const formPreviews = new WeakMap<Request, (request: Request) => Promise<Awaited<ReturnType<typeof previewSessionOfRequest>>>>();
  /** Each POST /__aronia/form's renderer of the posted page, set by the request that received it. */
  const postedRenders = new WeakMap<Request, (post: FormPost) => Promise<Response>>();
  /** What each post found out about its visitor and preview, until the page it draws takes it. */
  const postMemos = new WeakMap<FormPost, RequestMemo>();
  const formEndpoint: ((request: Request) => Promise<Response | null>) | null = options.forms === undefined
    ? null
    : createFormEndpoint({
      cmsUrl: baseUrl,
      ...(options.fetch ? { fetch: options.fetch } : {}),
      token: options.forms.token ?? (() => env("ARONIA_FORMS_TOKEN")),
      ...(options.forms.site !== undefined
        ? { site: options.forms.site }
        : options.site !== undefined
          ? { site: options.site }
          : {}),
      tagHeader,
      // Astro's clientAddress: from the connection (or an adapter's trusted proxy), never a header the visitor sent.
      visitorAddress: (request) => formContexts.get(request)?.clientAddress ?? null,
      ...(options.visitor
        ? {
            visitorGroups: async (request: Request) => {
              const read = formVisitors.get(request);
              if (read === undefined) return null;
              const visitor = await read();
              return visitor === null ? null : [...visitor.groups];
            },
          }
        : {}),
      previewToken: async (request: Request) => {
        // Null for a token that stopped working. A check that fails throws, and the endpoint then sends nothing.
        const read = formPreviews.get(request);
        const checked = read === undefined
          ? await previewSessionOfRequest(request, {
              baseUrl,
              ...(options.fetch ? { fetch: options.fetch } : {}),
            })
          : await read(request);
        return checked === null ? null : { token: checked.token, site: checked.session.site };
      },
      renderPage: async (request, post) => {
        const draw = postedRenders.get(request);
        if (draw === undefined) throw new Error("The form's page has no request to be drawn in.");
        return draw(post);
      },
      ...(options.forms.messages !== undefined ? { messages: options.forms.messages } : {}),
      ...(options.forms.timeoutMs !== undefined ? { timeoutMs: options.forms.timeoutMs } : {}),
      ...(options.forms.path !== undefined ? { path: options.forms.path } : {}),
      ...(options.publicOrigins !== undefined ? { publicOrigins: options.publicOrigins } : {}),
    });
  /** Requests whose missing page is counted: Astro runs the middleware for the 404 page with the same one. */
  const missed = new WeakSet<Request>();
  /** Requests whose visitor hook threw: their error page runs without the hook and without the page cache. */
  const hookFailed = new WeakSet<Request>();
  /** What a request read before it answered an empty 404: Astro renders 404.astro with the same request, whose answer carries it. */
  const missing = new WeakMap<Request, { tags: readonly string[]; headers: readonly [string, string][]; cacheControl: string | null }>();
  // Probe hosts are matched against the served sites' configured origins. The client keeps its answer a minute; after
  // that, the last known origins answer at once while a refresh runs in the background, so only the first lookup waits.
  // A first lookup waits at most a second, then answers the failed path while the read continues; for a few seconds
  // after a failure or timeout requests answer the failed path at once, but an in-flight read still fills the origins.
  const ORIGINS_MS = 60_000;
  const ORIGINS_TIMEOUT_MS = 1_000;
  const ORIGINS_RETRY_MS = 5_000;
  let knownOrigins: readonly string[] | null = null;
  let knownOriginsUntil = 0;
  let originsFailedUntil = 0;
  let originsLoading: Promise<readonly string[]> | null = null;
  const readOrigins = async (): Promise<readonly string[]> => {
    const sites = cms.siteId !== null ? [await cms.site()] : (await cms.sites()).items;
    return originsOf(sites);
  };
  const loadOrigins = (): Promise<readonly string[]> => {
    if (originsLoading === null) {
      const loading = readOrigins()
        .then((origins) => {
          knownOrigins = origins;
          knownOriginsUntil = Date.now() + ORIGINS_MS;
          originsFailedUntil = 0;
          return origins;
        })
        .catch((error: unknown) => {
          originsFailedUntil = Date.now() + ORIGINS_RETRY_MS;
          throw error;
        })
        .finally(() => {
          originsLoading = null;
        });
      // A timed-out request leaves this read running in the background; its rejection is still handled.
      void loading.catch(() => {});
      originsLoading = loading;
    }
    return originsLoading;
  };
  const loadOriginsWithin = async (atMost: number): Promise<readonly string[] | null> => {
    const loading = loadOrigins();
    let timer: ReturnType<typeof setTimeout> | undefined;
    try {
      return await Promise.race([
        loading,
        new Promise<null>((resolve) => {
          timer = setTimeout(() => resolve(null), atMost);
        }),
      ]);
    } finally {
      if (timer !== undefined) clearTimeout(timer);
    }
  };
  const matchesOrigins = (origins: readonly string[], host: string): boolean => origins.some((origin) => matchesProbeOrigin(origin, host));
  /**
   * The request's public URL. Astro's Node adapter builds `request.url` from the `Host` header only when
   * `security.allowedDomains` matches it, and otherwise falls back to `localhost`; the `Host` header itself still arrives.
   * When Astro's host is a probe host (`localhost`, an IP address) and `Host` names another host, take the header's host
   * (and port) on Astro's scheme unless that host is a probe host that is no configured origin of a served site, when
   * Astro's URL gives the first site as before; otherwise keep Astro's URL, which `allowedDomains` has then validated.
   * A failed origin read keeps Astro's URL and says so, so the response stays out of caches.
   */
  const publicUrlOf = async (request: Request, deadline: number | null): Promise<{ url: URL; failed: boolean }> => {
    const url = new URL(request.url);
    const host = request.headers.get("host")?.trim();
    if (host === undefined || host.length === 0 || !isProbeHost(url.hostname) || /[\s/\\?#@,]/.test(host)) return { url, failed: false };
    let named: URL;
    try {
      named = new URL(`${url.protocol}//${host}${url.pathname}${url.search}${url.hash}`);
    } catch {
      return { url, failed: false };
    }
    if (named.host === url.host) return { url, failed: false };
    if (!isProbeHost(named.hostname)) return { url: named, failed: false };
    if (knownOrigins !== null) {
      if (Date.now() >= knownOriginsUntil && originsLoading === null && Date.now() >= originsFailedUntil) void loadOrigins().catch(() => {});
      return { url: matchesOrigins(knownOrigins, host) ? named : url, failed: false };
    }
    if (Date.now() < originsFailedUntil) return { url, failed: true };
    const waitMs = deadline === null ? ORIGINS_TIMEOUT_MS : Math.min(ORIGINS_TIMEOUT_MS, deadline - Date.now());
    if (waitMs <= 0) return { url, failed: true };
    let origins: readonly string[] | null;
    try {
      origins = await loadOriginsWithin(waitMs);
    } catch {
      origins = null;
    }
    if (origins === null) {
      originsFailedUntil = Math.max(originsFailedUntil, Date.now() + ORIGINS_RETRY_MS);
      return { url, failed: true };
    }
    return { url: matchesOrigins(origins, host) ? named : url, failed: false };
  };

  return async (context, next) => {
    if (context.isPrerendered) {
      // A static page has no visitor: it reads as one who isn't signed in, whatever groups the token holds (as the loader does).
      // Nor is there a page view to limit: a static build has no request deadline.
      const bound = options.site !== undefined ? cms.forSite(options.site as SiteOf<S>) : cms;
      const limit = createPageCacheLimit();
      setAronia(context.locals, {
        client: bound.withVisitor(null), preview: null, page: null, tags: createTagCollector(),
        cacheAtMost: (seconds, by) => limit.atMost(seconds, by),
      });
      let response = await next();
      // Read whole, so a component's limit is in before it is looked at.
      if (response.body !== null) response = new Response(await response.arrayBuffer(), response);
      limit.close();
      if (limit.seconds === null) return response;
      // A built page is a file: whatever serves it decides how long it is cached, and only a new build changes it.
      if (!isDevelopment()) {
        (globalThis as { console?: { warn(...data: unknown[]): void } }).console?.warn(
          `Aronia: ${context.url.pathname} limits its cache to ${limit.seconds} seconds, but it is prerendered, so the built file stays until the next build. Render it on demand (export const prerender = false), or build the site again that often.`,
        );
      }
      const limited = limit.applyTo(response);
      limited.headers.delete(LIMITED_HEADER);
      return limited;
    }
    if (warnedDefaultOff && !warnedNoCache) {
      warnedNoCache = true;
      (globalThis as { console?: { warn(...data: unknown[]): void } }).console?.warn(
        "Aronia: the page cache is off because ARONIA_REVALIDATE_SECRET isn't set, so every request renders the page again. Configure a revalidate webhook to turn it on, or pass cache: null to silence this.",
      );
    }
    const request = context.request;
    // One limit for the whole page view: the first pass for a request sets it, and Astro's later passes for its error
    // page keep it (same Request), so an error page's reads get only what is left, never a new wait.
    let deadline = requestDeadlines.get(request);
    if (deadline === undefined && deadlineMs > 0) {
      deadline = Date.now() + Math.min(deadlineMs, MAX_TIMER_MS);
      requestDeadlines.set(request, deadline);
    }
    const requestDeadline = deadline ?? null;
    // Only the posted page takes what its post found out. Every other pass asks again, also one that a page rewrites to:
    // the page before it may have signed the visitor in or out.
    const drawing = currentFormPost();
    const memo: RequestMemo = (drawing === null ? undefined : postMemos.get(drawing)) ?? {};
    if (drawing !== null) postMemos.delete(drawing);
    const previewOf = (target: Request): Promise<Awaited<ReturnType<typeof previewSessionOfRequest>>> => {
      if (memo.preview === undefined) {
        const previewCheck = { baseUrl, ...(options.fetch ? { fetch: options.fetch } : {}) };
        memo.preview = previewSessionOfRequest(
          target,
          requestDeadline === null ? previewCheck : { ...previewCheck, timeoutMs: Math.max(1, requestDeadline - Date.now()) },
        );
      }
      return memo.preview;
    };
    const requestUrl = new URL(request.url);
    const revalidating = requestUrl.pathname === revalidatePath;
    const { url, failed: originsUnread } = revalidating ? { url: requestUrl, failed: false } : await publicUrlOf(request, requestDeadline);
    // A GET or HEAD has no body, so it can be wrapped with the public URL (the page cache keys on the request's URL). Any
    // other method keeps its request, since rebuilding it would consume the body the page reads; it gets the URL beside it.
    const address = request.method === "GET" || request.method === "HEAD" ? new Request(url, request) : request;
    const preview = await handlePreviewRequest(address, {
      baseUrl,
      ...(options.previewPath ? { basePath: options.previewPath } : {}),
      ...(options.secureCookie !== undefined ? { secureCookie: options.secureCookie } : {}),
      ...(options.fetch ? { fetch: options.fetch } : {}),
      ...(options.publicOrigins !== undefined ? { publicOrigins: options.publicOrigins } : {}),
    });
    if (preview) return preview;
    if (revalidating) {
      const secret = configuredSecret();
      if (!secret) return new Response("Revalidation isn't configured (ARONIA_REVALIDATE_SECRET).", { status: 404 });
      if (!revalidate || revalidateSecret !== secret) {
        revalidateSecret = secret;
        revalidate = createRevalidateHandler({
          secret,
          purge: async (tags) => {
            // Before the cache purge: a render after it must not join a read that began before it. The client given to
            // the middleware may be from another copy of the package, so its own method is called too when it has one.
            try {
              if (typeof cms.forgetReads === "function") cms.forgetReads();
            } catch {
              // A client from another version must not stop the other clients or the purge.
            }
            forgetReads();
            cache?.purge(tags);
            await options.purge?.(tags);
          },
        });
      }
      return revalidate(address);
    }

    const inPreview = previewTokenOfRequest(address) !== null;
    const collected = await collector?.handle(address, {
      publicUrl: url,
      site: async () => (await siteOfRequest(cms, { url: url.href }, { site: options.site ?? null })).site,
      preview: inPreview,
    });
    if (collected) return collected;

    // A visitor who isn't signed in (the hook says null, or there is no hook) reads as such, never with the token's groups:
    // a page read with groups is the visitor's alone, and one read without them may be cached publicly. The hook is
    // always asked, even with a preview cookie: a valid preview still reads its token's stack, but the hook's answer
    // is what the page reads as when the preview token is refused (and an answer with a preview cookie is never
    // public). If the hook throws, this request's error page is still rendered, without the hook and without touching
    // the cache: never the public page.
    let visitor: Visitor | null = null;
    let signedIn = false;
    const resolveVisitor = async (): Promise<Visitor | null> => {
      if (memo.visitor === undefined) {
        memo.visitor = (async () => {
          if (!options.visitor || hookFailed.has(request)) return null;
          try {
            return (await options.visitor(context)) ?? null;
          } catch (error) {
            hookFailed.add(request);
            console.error("Aronia: the visitor hook failed.", error);
            throw error;
          }
        })();
      }
      visitor = await memo.visitor;
      signedIn = visitor !== null;
      return visitor;
    };
    let renderedSite: string | null = options.site ?? cms.siteId;
    let adminOrigin: string | null = null;
    const renderPage = async (limit: PageCacheLimit): Promise<Response> => {
      const session = await previewOf(address);
      adminOrigin = session?.session.adminOrigin ?? null;
      const tags = createTagCollector();
      const stega = session !== null && previewWantsStega(session.session, options.stega);
      const added = new Headers();
      const missingRead = missing.get(request);
      if (missingRead !== undefined) {
        tags.add(missingRead.tags);
        for (const [name, value] of missingRead.headers) added.set(name, value);
        if (missingRead.cacheControl !== null && !/\bno-store\b/i.test(added.get("Cache-Control") ?? "")) added.set("Cache-Control", missingRead.cacheControl);
      }
      // The request's site (the option, the client's own, the preview token's, or the host name's): every read through
      // the client goes there. An app serving several sites picks it per request, so its pages vary on the host. A host
      // that is no site's leaves the client unbound and resolvePage answers 404.
      // Every read of this page shares the page view's deadline: the site's choice, the resolve, the page's own reads
      // and its error page's.
      const limited: AroniaClient<S> = requestDeadline === null ? cms : cms.withDeadline(requestDeadline);
      let bound: AroniaClient<S> = limited;
      let unknownHost: AroniaError | undefined;
      try {
        const { site, perRequest } = await siteOfRequest(limited, { url: url.href }, { site: options.site ?? null, preview: session?.session ?? null });
        renderedSite = site;
        requestSites.set(address, site);
        bound = limited.forSite(site as SiteOf<S>);
        if (perRequest) added.set("Vary", "Host");
      } catch (error) {
        if (!isAroniaError(error, "not_found")) throw error;
        unknownHost = error;
        added.set("Cache-Control", "no-store");
      }
      const client = (session ? bound.withToken(session.token).withStega(stega).withHints(true) : bound.withVisitor(visitor)).withTags(tags);
      setAronia(context.locals, {
        client, preview: session?.session ?? null, page: null, tags, url, responseHeaders: added,
        cacheAtMost: (seconds, by) => limit.atMost(seconds, by),
        ...(unknownHost ? { unknownHost } : {}),
      });
      let response: Response;
      try {
        response = await next();
        // Read the 404 page whole, so a failing layout is caught here and its reads reach the tags.
        if (missingRead !== undefined && response.body !== null) response = new Response(await response.arrayBuffer(), response);
      } catch (error) {
        if (missingRead === undefined) throw error;
        console.error("Aronia: the 404 page failed:", error);
        return new Response("Not found", { status: 404, headers: { "Cache-Control": "no-store", "Content-Type": "text/plain" } });
      }
      // An error (a 500, the CMS unavailable or out of time) is never kept, also when the page read nothing or set
      // private, max-age=0: the protection headers are added on the way out.
      if (!cacheableStatus(response.status) && !/\bno-store\b/i.test(response.headers.get("Cache-Control") ?? "")) {
        added.set("Cache-Control", session ? "private, no-store" : "no-store");
      }
      if (missingRead === undefined && response.status === 404 && response.body === null) {
        const own = response.headers.get("Cache-Control");
        // With a preview cookie only the answer's own no-store stands: its own private could still be kept by the browser.
        const ownPrivate = own !== null && (inPreview ? /\bno-store\b/i : /\b(private|no-store)\b/i).test(own);
        missing.set(request, {
          tags: [...tags.tags],
          headers: [...added],
          cacheControl: ownPrivate ? own : null,
        });
        // Astro may send this answer as it is (an endpoint's) or around a prerendered page, so what may not be shared says so here.
        const unshared = added.get("Cache-Control") ?? (session ? "private, no-store" : signedIn || inPreview ? "private, max-age=0" : null);
        if (ownPrivate || unshared === null) return response;
        const headers = new Headers(response.headers);
        headers.set("Cache-Control", unshared);
        return new Response(null, { status: response.status, statusText: response.statusText, headers });
      }
      // A path gone for good (410), marked by resolvePage: the site's not-found page (404.astro), with status 410,
      // and not counted as missing. Astro refuses to rewrite an on-demand page to a prerendered 404 page, so then
      // the answer is a short plain HTML body (with status 410 and the cache headers and tags kept).
      if (isGone(context.locals) && response.status === 410 && response.body === null) {
        let page: Response | null = null;
        try {
          page = await next("/404");
        } catch (error) {
          // A prerendered 404 page: Astro has no supported way to render it from an on-demand route. Anything else is the
          // site's own page failing: said in the log, and the short answer isn't kept.
          if (!isPrerenderedRefusal(error)) {
            console.error("Aronia: the 404 page failed for a path that is gone (410):", error);
            added.set("Cache-Control", "no-store");
          }
        }
        if (page !== null && page.status >= 500) response = page;
        else if (page?.body != null) response = new Response(page.body, { status: 410, statusText: "Gone", headers: page.headers });
        else {
          response = new Response("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>410 Gone</title></head><body><h1>Gone</h1></body></html>", {
            status: 410,
            statusText: "Gone",
            headers: { "Content-Type": "text/html; charset=utf-8" },
          });
        }
      }
      // Read a page whole (unless streaming), so what its components read while it streamed is in its tags too.
      const html = !options.stream && (response.headers.get("content-type") ?? "").startsWith("text/html") && response.body !== null;
      let body: ArrayBuffer | string | ReadableStream<Uint8Array> | null = html ? await response.arrayBuffer() : response.body;
      // With marks, a page keeps them in its text only (and the attributes the overlay reads), as Aronia.Razor's do: a
      // template's own class name, URL or head can't break. Islands are left as rendered, since they hydrate from them.
      const unmarked = stega && body instanceof ArrayBuffer ? withMarksInTextOnly(new TextDecoder().decode(body), { keep: ["astro-island"] }) : null;
      if (unmarked !== null) body = unmarked;
      const entry = added.get(ENTRY_HEADER);
      // What the request's host decided (the site by its name; resolvePage: Vary: Host with a host per locale, no-store for a
      // host that is no origin). It holds for a response without tags too: the site itself (`client.site()`) has none.
      const addTo = (headers: Headers): void => {
        const vary = added.get("Vary");
        if (vary !== null && !(headers.get("Vary") ?? "").toLowerCase().split(",").map((n) => n.trim()).includes("host")) headers.append("Vary", vary);
        const noStore = added.get("Cache-Control");
        if (noStore !== null) headers.set("Cache-Control", noStore);
      };
      if (tags.tags.length === 0 && !session && !signedIn) {
        if (!inPreview && !html && !response.headers.has(tagHeader) && entry === null && !added.has("Vary") && !added.has("Cache-Control")) return response;
        const headers = new Headers(response.headers);
        addTo(headers);
        // A refused preview cookie is still never public, whatever the route set (no-store is stronger and stays).
        if (inPreview && !/\bno-store\b/i.test(headers.get("Cache-Control") ?? "")) headers.set("Cache-Control", "private, max-age=0");
        if (entry !== null) headers.set(ENTRY_HEADER, entry);
        if (renderedSite !== null) headers.set(SITE_HEADER, renderedSite);
        return new Response(body, { status: response.status, statusText: response.statusText, headers });
      }
      const headers = new Headers(response.headers);
      if (unmarked !== null) headers.delete("Content-Length");
      if (renderedSite !== null) headers.set(SITE_HEADER, renderedSite);
      addTo(headers);
      if (entry !== null) headers.set(ENTRY_HEADER, entry);
      const origin = added.get(ORIGIN_HEADER);
      if (origin !== null) headers.set(ORIGIN_HEADER, origin);
      const merged = [...new Set([...tagsOf(headers.get(tagHeader)), ...tags.tags])];
      if (merged.length > 0) headers.set(tagHeader, merged.join(","));
      const previous = headers.get("Cache-Control");
      // An error (a 500, the CMS unavailable) is never cached for a year: only a page, a redirect, a not-found or gone is.
      // A page read for a signed-in visitor is theirs alone; a restricted page's 401 or 403 is never kept. A valid
      // preview is always private, no-store, whatever the route set; a request that carried a preview cookie that
      // was refused is never public either: at least private, max-age=0.
      const mine = session
        ? "private, no-store"
        : !cacheableStatus(response.status)
          ? "no-store"
          : signedIn || inPreview
            ? "private, max-age=0"
            : (options.cacheControl ?? PUBLIC);
      // A page's own private or no-store wins on a cacheable status, but never over a valid preview and never over a
      // refused preview cookie (which is at least private, max-age=0); on an error only no-store does, so a signed-in
      // visitor's error page is never private, max-age=0 either.
      const previousWins = previous !== null
        && !session
        && (/\bno-store\b/i.test(previous) || (!inPreview && cacheableStatus(response.status) && /\bprivate\b/i.test(previous)));
      headers.set("Cache-Control", previous !== null && previousWins ? previous : mine);
      return new Response(body, { status: response.status, statusText: response.statusText, headers });
    };

    /** The page with the shortest limit set while it was made on its `Cache-Control`, before the page cache sees it. */
    const render = async (): Promise<Response> => {
      const limit = limitOf(request);
      const outer = rendering.get(context.locals);
      rendering.set(context.locals, limit);
      let response: Response;
      try {
        // Each pass counts its own copies of a form. A page drawn inside another (a rewrite) keeps the post and the
        // request the visitor sent, whose address and cookies decide the sent message.
        response = await withFormRequestScope(currentFormPost(), () => renderPage(limit), currentFormRequest() ?? request);
      } finally {
        if (outer) rendering.set(context.locals, outer);
        else rendering.delete(context.locals);
      }
      // From here the headers are final (a streaming page has sent them). Not after an empty 404 or an error: Astro runs
      // the 404 or 500 page for this same Request next, and it may set its limit too.
      if (response.body !== null && response.status < 500) limit.close();
      return limit.applyTo(response);
    };

    /** Draws the posted page again for a plain form post, with a real GET rewrite through the whole middleware chain. */
    const renderPosted = async (post: FormPost, postedRequest: Request): Promise<Response> => {
      const pageUrl = new URL(post.page, url);
      const inner = formPageRequest(postedRequest, pageUrl);
      await resolveVisitor();
      postMemos.set(post, memo);
      return withFormRequestScope(post, () => context.rewrite(inner));
    };

    // POST /__aronia/form (and 405 for anything else there): the endpoint's answer is complete, kept out of the page
    // cache below, and the posted page is drawn again through the same renderer above.
    if (formEndpoint !== null && url.pathname === (options.forms?.path ?? FORM_ENDPOINT)) {
      const formRequest = request.method === "POST" ? requestWithUrl(request, url) : address;
      formContexts.set(formRequest, context);
      formVisitors.set(formRequest, resolveVisitor);
      formPreviews.set(formRequest, previewOf);
      postedRenders.set(formRequest, (post) => renderPosted(post, formRequest));
      const answered = await formEndpoint(formRequest);
      if (answered !== null) return secured(capped(answered, renderedSite), url, adminOrigin);
    }
    await resolveVisitor();

    // A page rewritten to (this pass, inside another's render) hands its limit and age on, also when it came from the cache.
    const outer = rendering.get(context.locals);
    // A request with the sent cookie or the form's query parameter never reads from or fills the page cache, and its
    // answer is no-store (docs/spec/14-forms.md#the-page-cache-and-the-message).
    const formBypass = bypassesPageCacheForForm(request) || currentFormPost() !== null;
    // Requests in preview never touch the cache (their responses are private, no-store anyway), nor do a signed-in visitor's
    // or one whose visitor hook failed. A request whose origin lookup failed may have fallen back to the first site, so
    // it is never kept or answered from it.
    const response = cache && !inPreview && !signedIn && !originsUnread && !hookFailed.has(request) && !formBypass ? await cache.handle(address, render, { deadline: requestDeadline }) : await render();
    outer?.include(response);
    // Outside the cache, so a page it answers counts too. Astro shows 404.astro for an empty 404, through this middleware
    // again or, when that page is prerendered, without it: so it counts here, as the page it becomes, and only once.
    if (collector && !missed.has(request)) {
      const becomesPage = response.status === 404 && response.body === null;
      if (becomesPage) missed.add(request);
      const page = becomesPage ? new Response(null, { status: 404, headers: { "Content-Type": "text/html" } }) : response;
      collector.page(address, page, { publicUrl: url, site: renderedSite, preview: inPreview });
    }
    const final = originsUnread || formBypass ? withoutTagHeaders(withNoStore(response), tagHeader) : response;
    return secured(capped(final, renderedSite), url, adminOrigin);
  };
}
