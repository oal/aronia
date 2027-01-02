// The server half of the adapter (docs/spec/07-frontend.md#per-framework): import it from server functions and from
// src/server.ts only. It reads the preview cookie, sets the page's Cache-Tag and Cache-Control headers, mounts the
// preview routes and the revalidate endpoint, and keeps a page cache that a publish purges by tag.

import { AsyncLocalStorage } from "node:async_hooks";
import { isNotFound, isRedirect, notFound, redirect } from "@tanstack/react-router";
import { getRequest, getRequestHeader, getRequestUrl, getResponseHeader, setResponseHeader, setResponseStatus } from "@tanstack/react-start/server";
import {
  AroniaError,
  DEFAULT_DEADLINE_MS,
  ENTRY_HEADER,
  LIMITED_HEADER,
  ORIGIN_HEADER,
  PAGE_CACHE_LIMIT_HEADER,
  SITE_HEADER,
  aroniaUrl,
  budgetTags,
  checkedFrameAncestors,
  contentSecurityPolicy,
  createPageCacheLimit,
  createTagCache,
  createTagCollector,
  createRevalidateHandler,
  DeadlineError,
  forgetReads,
  isAroniaError,
  isDeadlineError,
  isDevelopment,
  isRestrictedError,
  localImages,
  secureHeaders,
  uncachedError,
  withImagesFrom,
  type AnyEntry,
  type AroniaClient,
  type ContentSecurity,
  type PageCacheLimit,
  type ResolvedEntry,
  type SchemaShape,
  type Site,
  type SiteOf,
  type TagCache,
  type Visitor,
} from "@aronia-cms/client";
import { createCollector } from "@aronia-cms/client/collector";
import {
  handlePreviewRequest,
  previewSessionOf,
  previewSessionOfRequest,
  PREVIEW_SLOT_HEADER,
  previewTokenOfRequest,
  previewWantsStega,
  readsPreviewSelector,
  redirectOfRequest,
  resolveOfRequest,
  requestedPreviewSlot,
  siteOfRequest,
  type PreviewSession,
} from "@aronia-cms/preview";
import {
  createFormEndpoint,
  type FormMessages,
  type FormMessagesInput,
  type FormPost,
} from "@aronia-cms/forms";
import { bypassesPageCacheForForm, currentFormPost, withFormPost } from "./forms.js";
import { hashScripts, provideNonce } from "./nonce.js";

export { createTagCache } from "@aronia-cms/client";
export type { ContentSecurity, TagCache } from "@aronia-cms/client";

/** The confirmed admin origin of a page in the admin's pane, from `withRequest` to the handler, which takes it off again. */
const ADMIN_HEADER = "Aronia-Preview-Admin";

/** The hashes of a page's inline scripts, kept with it in the page cache; the handler takes them off again. */
const SCRIPTS_HEADER = "Aronia-Scripts";
/** `SCRIPTS_HEADER` on the answer to a HEAD, whose page wasn't there to read. */
const UNREAD = "unread";

/** The nonce of the page being rendered (nonce.ts). */
const nonces = new AsyncLocalStorage<string>();
provideNonce(() => nonces.getStore());

/** Checks a path sent to a server function (it arrives over the wire on client-side navigations). */
export function pathInput(path: unknown): string {
  if (typeof path !== "string" || !path.startsWith("/") || path.startsWith("//") || path.length > 2048) {
    throw new TypeError("Expected a path that starts with '/'.");
  }
  return path;
}

export interface RequestOptions {
  /** The CMS's base URL, for the preview check. Default: the client's own. */
  baseUrl?: string;
  /**
   * The site to read, by id, for an app that serves several (docs/spec/07-frontend.md#which-site-and-locale). Without it
   * the client's own site is read (`createClient`'s `site`, or the schema's only one); on a schema with several sites,
   * the host's only served site, else the preview token's site in preview, else the site the request's host name is
   * an origin (or an alias) of.
   */
  site?: string;
  /** The response header that carries cache tags. Default `Cache-Tag`. */
  tagHeader?: string;
  /** A fetch implementation for the preview check (and the handler's preview routes). Defaults to the global `fetch`. */
  fetch?: typeof fetch;
  /** `Cache-Control` for published pages. Default `public, max-age=0, s-maxage=31536000, stale-while-revalidate=60`: a CDN (or the page cache) keeps them until a publish purges them. */
  cacheControl?: string;
  /**
   * Stega marks in the admin's preview pane (docs/spec/07-frontend.md#stega): reads ask for them while the session has
   * a confirmed admin origin, so the overlay maps text to its fields without `editable()`. `false` for a front end that
   * can't take marked strings. Default true.
   */
  stega?: boolean;
  /**
   * The visitor the page is read for (docs/spec/07-frontend.md#members-only-content), from the app's own sign-in, never
   * from the request: a signed-in visitor's visibility groups (the client needs a read token holding them; the page is
   * `private`), or `null` for a visitor who isn't signed in (public content only). Left out, the page is read as for the
   * visitor `aroniaHandler`'s `visitor` hook named, else as one who isn't signed in, never with all of the read token's
   * groups: the page is cached publicly then.
   */
  visitor?: Visitor | null;
  /**
   * The most the reads of this call may take, in milliseconds from now. The earliest of this and the page view's
   * deadline (`aroniaHandler`'s `deadlineMs`) applies.
   */
  deadlineMs?: number;
}

/** What a request handler's page view carries to the server functions it runs: its deadline, visitor and preview. */
interface PageView {
  /** The shortest cache limit set while the page is made. */
  limit: PageCacheLimit;
  deadline: number | null;
  visitor: Visitor | null;
  /**
   * The request's preview: undefined until checked, null when there is none or the token was refused, or the
   * checked session. When the handler has checked it, withRequest uses it rather than asking the CMS again.
   */
  preview: CheckedPreview | null | undefined;
}

/** The page view of the request being handled, set by aroniaHandler around the app's handler. */
const pageViews = new AsyncLocalStorage<PageView>();

/** The limits of requests without `aroniaHandler` around them. */
const requestLimits = new WeakMap<Request, PageCacheLimit>();

function limitOfRequest(): PageCacheLimit {
  const view = pageViews.getStore();
  if (view) return view.limit;
  const request = getRequest();
  let limit = requestLimits.get(request);
  if (!limit) requestLimits.set(request, (limit = createPageCacheLimit()));
  return limit;
}

/** Puts the limit on the response headers as they are now; a later read's `Cache-Control` gets it again. */
function writeLimit(limit: PageCacheLimit): void {
  if (limit.seconds === null) return;
  const current = getResponseHeader("Cache-Control");
  if (current != null) setResponseHeader("Cache-Control", limit.apply(current));
  else if (limit.seconds === 0) setResponseHeader("Cache-Control", "no-store");
  setResponseHeader(LIMITED_HEADER, String(limit.seconds));
  if (isDevelopment()) setResponseHeader(PAGE_CACHE_LIMIT_HEADER, limit.describe()!);
}

/**
 * Limits how long any shared cache may keep the page this request renders, in seconds, from a server function (a loader's):
 * `if (page.entry.type === "poll") cacheAtMost(60)`. The shortest limit of the request wins, in any order, over every
 * server function's `cacheControl`, which it never lengthens; `private` and `no-store` win over it. Zero, a negative
 * number and less than a second mean `no-store`. In development the answer's `X-Aronia-Cache-Limit` names the limit and what set it (`by`, else the caller's
 * file), and a call after the headers are sent throws (docs/spec/07-frontend.md#cache-limits).
 */
export function cacheAtMost(seconds: number, by?: string): void {
  const limit = limitOfRequest();
  limit.atMost(seconds, by);
  writeLimit(limit);
}

/** The longest a JavaScript timer (and so a deadline) can be set for: 2^31 - 1 ms, about 24.8 days. */
const MAX_TIMER_MS = 2_147_483_647;

/** Environment variables where the runtime has them (Node, Bun, Deno's Node compatibility), none on others. */
function env(name: string): string | undefined {
  return (globalThis as { process?: { env: Record<string, string | undefined> } }).process?.env[name];
}

/** Adds `Host` to the response's `Vary` (a page on a site with a host per locale is a different page on each host). */
function varyOnHost(): void {
  const names = (getResponseHeader("Vary") ?? "").split(",").map((n) => n.trim()).filter((n) => n.length > 0);
  if (!names.some((n) => n.toLowerCase() === "host" || n === "*")) setResponseHeader("Vary", [...names, "Host"].join(", "));
}

/** Splits a `Cache-Tag` value into its tags. */
function tagsOf(value: string | null | undefined): string[] {
  return (value ?? "").split(",").map((t) => t.trim()).filter((t) => t.length > 0);
}

/**
 * The error a failed read throws, without the CMS's address: Start writes a thrown error into the page's HTML (and into
 * a server function's answer), and the client's errors name the URL they asked for. The original goes to the server's
 * log; the thrown one keeps its status, code and reason (and its trace id and cache tags). In development
 * (`isDevelopment()`) it is the original, which the starters' error pages show there. What passes as it is: a restricted
 * read (the CMS's own answer about the page, which the error page reads), the router's redirects and not-founds, and the
 * app's own errors, unless one names the CMS's host or is a failed `fetch` (a TypeError with a cause). What a visitor's
 * address can cause by itself (a bad cursor, an entry that isn't there) is one line in the log, not a failure with a stack.
 */
function withoutAddress(error: unknown, baseUrl: string): unknown {
  if (isDevelopment() || isRestrictedError(error) || isRedirect(error) || isNotFound(error) || !(error instanceof Error)) return error;
  const ours = isAroniaError(error);
  if (!ours && !(error instanceof TypeError && error.cause !== undefined) && !namesHost(error.message, baseUrl)) return error;
  const { console } = globalThis as { console?: { error(...data: unknown[]): void; warn(...data: unknown[]): void } };
  if (ours && (error.code === "usage" || error.code === "not_found")) console?.warn(`Aronia: the CMS refused a read (${error.reason ?? error.code}): ${error.message}`);
  else console?.error("Aronia: a read from the CMS failed.", error);
  if (!ours) return new Error("A request failed on the server. Its log has the details.");
  const { status, code, reason, traceId, cacheTags } = error;
  const title = `The CMS couldn't answer (${reason === null ? code : `${code}: ${reason}`}). The server's log has the details.`;
  const problem = { title, status, code, reason, detail: null, hint: null, fix: null, errors: [], ...(traceId === null ? {} : { traceId }) };
  return isDeadlineError(error) ? new DeadlineError(problem, { cacheTags }) : new AroniaError(problem, { cacheTags });
}

/** Whether a text names the CMS's host, with or without its port, as a name of its own (`cms`, not `cmsless`). */
function namesHost(text: string, baseUrl: string): boolean {
  let name = baseUrl;
  try {
    name = new URL(baseUrl).hostname || baseUrl;
  } catch {
    // Not a URL: look for it as it is.
  }
  return new RegExp(`(?<![\\w.-])${name.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")}(?![\\w-])`, "i").test(text);
}

type CheckedPreview = Awaited<ReturnType<typeof previewSessionOf>>;

const checkedPreviews = new WeakMap<Request, Map<string, Promise<CheckedPreview>>>();

/**
 * The request's preview, checked once per request and CMS: the loaders of a page rendered on the server share it, so its
 * `cursor` is from before any of them read content, and an edit between two of them isn't lost
 * (docs/spec/07-frontend.md#a-change-the-stream-missed).
 */
function sessionOfRequest(baseUrl: string, check: () => Promise<CheckedPreview>): Promise<CheckedPreview> {
  const request = getRequest();
  let checks = checkedPreviews.get(request);
  if (!checks) checkedPreviews.set(request, (checks = new Map()));
  let checked = checks.get(baseUrl);
  if (!checked) checks.set(baseUrl, (checked = check()));
  return checked;
}

/**
 * Runs server-side reads for the current request: the client is bound to the request's preview token (from the
 * HttpOnly cookie, checked with the CMS) and a tag collector, and the response gets the collected `Cache-Tag` header
 * (failures included, so a 404 or 410 is purged when the page appears) and `Cache-Control` (`private, no-store` in preview).
 * A page whose loaders call several server functions gets the union of their tags (the response's header is the
 * request's one collector), and a `private`/`no-store` Cache-Control set by any of them wins.
 * A failed read is logged and thrown without the CMS's address (`withoutAddress`), except in development.
 */
export async function withRequest<S extends SchemaShape, T>(
  cms: AroniaClient<S>,
  run: (client: AroniaClient<S>, preview: PreviewSession | null) => Promise<T>,
  options: RequestOptions = {},
): Promise<T> {
  // The slot the request names (the admin's pane: a server function's header, a page load's query parameter).
  const request = { url: getRequestUrl().href, headers: { get: (name: string) => getRequestHeader(name) ?? null } };
  const slot = requestedPreviewSlot(request);
  // The selector cookie only for a load into a frame (a tab of the site's own isn't in a frame's preview).
  const selector = readsPreviewSelector(request);
  const baseUrl = options.baseUrl ?? cms.baseUrl;
  // The page view's deadline and visitor, as aroniaHandler set them for this request; a call of its own may name a
  // shorter deadline and a visitor of its own.
  const view = pageViews.getStore();
  const asked = options.deadlineMs;
  if (asked !== undefined && !(Number.isFinite(asked) && asked >= 0)) {
    throw new TypeError(`deadlineMs must be a number of milliseconds, 0 or more; it is ${String(asked)}.`);
  }
  let deadline = view?.deadline ?? null;
  if (asked !== undefined && asked > 0) {
    const at = Date.now() + Math.min(asked, MAX_TIMER_MS);
    deadline = deadline === null ? at : Math.min(deadline, at);
  }
  const visitor = options.visitor !== undefined ? options.visitor : (view?.visitor ?? null);
  const previewOptions = {
    baseUrl,
    slot,
    selector,
    ...(options.fetch ? { fetch: options.fetch } : {}),
    ...(deadline === null ? {} : { timeoutMs: Math.max(1, deadline - Date.now()) }),
  };
  // The handler checked the preview for the whole request when it was given a preview cookie.
  const preview = view?.preview !== undefined
    ? view.preview
    : await sessionOfRequest(baseUrl, () => previewSessionOf(getRequestHeader("cookie"), previewOptions)).catch((error: unknown) => {
      throw withoutAddress(error, baseUrl);
    });
  const tags = createTagCollector();
  // An error (a 500, the CMS unavailable) is never cached for a year: only a page, a redirect, a not-found or gone is (each
  // tagged, so a publish purges it).
  let failed = false;
  let resolvedSite: string | null = null;
  try {
    // Every read of this page shares the page view's deadline: the site's choice, the resolve, the page's own reads.
    const limited: AroniaClient<S> = deadline === null ? cms : cms.withDeadline(deadline);
    // The request's site (the option, the client's own, the preview token's, or the host name's): every read through
    // the client goes there. An app serving several sites picks it per request, so its pages vary on the host.
    const { site, perRequest } = await siteOfRequest(limited, request, { site: options.site ?? null, preview: preview?.session ?? null });
    resolvedSite = site;
    if (perRequest) varyOnHost();
    const bound = limited.forSite(site as SiteOf<S>);
    const client = (preview ? bound.withToken(preview.token).withStega(previewWantsStega(preview.session, options.stega)).withHints(true) : bound.withVisitor(visitor)).withTags(tags);
    return await run(client, preview?.session ?? null);
  } catch (error) {
    failed = !isRedirect(error) && !isNotFound(error);
    if (isRestrictedError(error)) {
      // A page the visitor isn't admitted to: 401 (sign in) or 403, never kept by a shared cache. The route's error
      // component renders the starter's "sign in to read this" page for it.
      setResponseStatus(error.status);
      setResponseHeader("Cache-Control", "private, no-store");
    }
    throw withoutAddress(error, baseUrl);
  } finally {
    if (resolvedSite !== null) setResponseHeader(SITE_HEADER, resolvedSite);
    if (preview) setResponseHeader(ADMIN_HEADER, preview.session.adminOrigin ?? "none");
    const tagHeader = options.tagHeader ?? "Cache-Tag";
    const merged = [...new Set([...tagsOf(getResponseHeader(tagHeader)), ...tags.tags])];
    if (merged.length > 0) setResponseHeader(tagHeader, merged.join(","));
    const previous = getResponseHeader("Cache-Control");
    const mine = preview
      ? "private, no-store"
      : failed
        ? "no-store"
        : visitor !== null
          ? "private, max-age=0"
          : (options.cacheControl ?? "public, max-age=0, s-maxage=31536000, stale-while-revalidate=60");
    // A private or no-store header set by one of the request's server functions wins on a successful read; a failed
    // read is no-store (or private, no-store in preview or for a restricted page) whatever was set before.
    const previousWins = previous != null && (/\bno-store\b/i.test(previous) || (!failed && /\bprivate\b/i.test(previous)));
    setResponseHeader("Cache-Control", previous != null && previousWins ? previous : mine);
    writeLimit(limitOfRequest());
  }
}

let siteWarned = false;

/** The site for the head (`cms.site()`), or null with a warning (once per process) when the host can't say. */
async function readSite<S extends SchemaShape>(client: AroniaClient<S>): Promise<Site | null> {
  try {
    return await client.site();
  } catch (error) {
    if (!siteWarned) {
      siteWarned = true;
      (globalThis as { console?: { warn(...data: unknown[]): void } }).console?.warn(
        "Aronia: the site couldn't be read (GET /sites/{site}), so pages are rendered noindex and without absolute URLs until it can.",
        error,
      );
    }
    return null;
  }
}

/**
 * What the catch-all route's loader gets: the page, the preview session (null outside preview), and the site as the
 * host configures it in this environment (`cms.site()`: its origin and whether it may be indexed, for `seoHead`; null
 * when it couldn't be read, which `seoHead` renders `noindex`).
 */
export interface LoadedPage<E extends AnyEntry> {
  page: ResolvedEntry<E>;
  preview: PreviewSession | null;
  site: Site | null;
}

/**
 * Resolves the path for the catch-all route (docs/spec/07-frontend.md#routing-one-catch-all-route), in a server
 * function: a page comes back typed with the preview session and the site (read beside it); a redirect is thrown as the
 * router's redirect (an absolute location too) and a missing route as its not-found, so the response gets the right status.
 * A path gone for good (410) throws the not-found too, with status 410. A page the visitor (`options.visitor`) isn't
 * admitted to throws the client's `RestrictedError` with the response's status set to 401 or 403
 * (docs/spec/07-frontend.md#members-only-content).
 */
export async function loadPage<S extends SchemaShape>(cms: AroniaClient<S>, path: string, options: RequestOptions = {}) {
  return withRequest(
    cms,
    async (client, preview) => {
      try {
        // The site is for the head (a host that can't say leaves the page without absolute URLs and `noindex`:
        // seoHead fails closed on a null site) and, with a host per locale, for the request's locale. It is kept a
        // minute (cms.site()), so reading it first costs a round trip only then.
        const site = await readSite(client);
        // With a host per locale the request's host names the locale (in the admin's pane, the locale it names); a host
        // that is no locale's origin is resolved by its full URL (an alias redirects; an unknown host is a 404 on an
        // indexable site).
        const request = { url: getRequestUrl().href, headers: { get: (name: string) => getRequestHeader(name) ?? null } };
        const { result, locale, offOrigin } = await resolveOfRequest(site, request, { path, preview: preview !== null }, {
          byPath: (locale) => client.resolve(path, locale === undefined ? undefined : { locale: locale as S["sites"][keyof S["sites"]]["locales"] & string }),
          byUrl: (url) => client.resolveUrl(url),
        });
        // With a host per locale the page depends on the host (the page cache keys it by host only then), and a page
        // for a host that is no origin of the site (a health check's IP, a staging copy's dev server) is noindex and
        // kept out of caches, so made-up hosts never take a cached page's place.
        if (site?.urlStrategy === "hostPerLocale") varyOnHost();
        // A page rendered without the site (noindex, no absolute URLs) is never kept either: a cached noindex page would
        // outlive the blip that made it.
        if (offOrigin || (site === null && preview === null)) setResponseHeader("Cache-Control", "no-store");
        // On any other site the page names its origin, so the page cache serves it on that host only and an alias's
        // request reaches resolve and its redirect.
        if (site !== null && site.urlStrategy !== "hostPerLocale" && site.origin !== null) setResponseHeader(ORIGIN_HEADER, site.origin);
        if (result.kind === "redirect") {
          throw redirect({ href: redirectOfRequest(result, site, locale, preview !== null), statusCode: result.status });
        }
        if (result.kind === "gone") {
          setResponseStatus(410, "Gone");
          throw notFound({ data: { gone: true } });
        }
        // Which page this is, for the count of what bots fetch: the handler takes it off again.
        setResponseHeader(ENTRY_HEADER, `${result.entry.id};${result.entry.locale}`);
        return { page: result, preview, site: offOrigin && site !== null ? { ...site, indexable: false } : site };
      } catch (error) {
        if (isAroniaError(error, "not_found")) throw notFound();
        throw error;
      }
    },
    options,
  ).catch((error: unknown) => {
    // A host that is no site's (an app serving several, on an indexable site) is a not-found too.
    if (isAroniaError(error, "not_found")) throw notFound();
    throw error;
  });
}

/**
 * A client bound to the site of a request outside a page's server function, such as a server route's `/sitemap.xml`
 * or `/robots.txt`, by the same rule as `withRequest` (the `site` option, the client's own, else the request's host name;
 * no preview): an app serving several sites answers each host with its own site's routes and indexability, so what a shared
 * cache may keep of it says `Vary: Host`. It reads as a visitor who isn't signed in unless `visitor` names one, as
 * `withRequest`'s does (docs/spec/07-frontend.md#members-only-content); what is read for a signed-in one is theirs alone, so
 * the route answers `private`. `client.withVisitor(undefined)` reads with all of the read token's groups.
 */
export async function clientForRequest<S extends SchemaShape>(
  cms: AroniaClient<S>,
  request: Request,
  options: Pick<RequestOptions, "site" | "visitor"> = {},
): Promise<AroniaClient<S>> {
  const { site } = await siteOfRequest(cms, request, { site: options.site ?? null });
  return cms.forSite(site as SiteOf<S>).withVisitor(options.visitor ?? null);
}

/** The forms part of `aroniaHandler`: `POST /__aronia/form`, and sending each submission on to the CMS. */
export interface FormsHandlerOptions {
  /**
   * The visitor's address, for the rate limit and a spam check only. No default: the site gives it, from its own
   * request after whatever proxy it trusts, never from a header the visitor sent.
   */
  visitorAddress: (request: Request) => string | null | undefined | Promise<string | null | undefined>;
  /**
   * The site a form is submitted to. Default: the handler's `site` option, else `main`. In preview the session's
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

export interface AroniaHandlerOptions {
  /** The CMS's base URL, for the preview routes and the statistics. Default `ARONIA_URL`; an app whose client gets its address another way passes `cms.baseUrl`. */
  baseUrl?: string;
  /**
   * Forms (docs/spec/14-forms.md): mounts `POST /__aronia/form`, which checks the answer comes from the site,
   * sends it to the CMS and answers JSON for a fetch or a 303 or the page again for a plain form post. Without it,
   * the site has no forms endpoint. Requires `visitorAddress`.
   */
  forms?: FormsHandlerOptions;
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
  /**
   * The site a page belongs to when its response's tags name none, for the tag budget. `withRequest` passes the
   * request's resolved site in a header instead; this is for a handler whose pages don't use it.
   */
  site?: string;
  /**
   * The statistics module's part (docs/spec/07-frontend.md#statistics): `/__aronia/collect`, which the page's
   * `<AroniaStatistics>` and search boxes post to, and the count of what bots fetch, sent to the CMS with
   * `ARONIA_STATISTICS_TOKEN` (without it nothing is counted). `false` leaves both out. Default true.
   */
  statistics?: boolean;
  /**
   * What pages may load beyond the site itself, sent as their `Content-Security-Policy` (docs/spec/09-security.md#a-sites-pages):
   * `{ scripts: ["https://plausible.io"] }`, or `{}` for nothing more. The app's router must have `ssr: routerNonce()`,
   * which is how its own inline scripts are known. A page is read whole before it is sent, since the header lists those by hash.
   * Left out, pages say who may frame them and nothing about what they load. A page that comes compressed from the app
   * (`Content-Encoding`) is passed on as it is, without this policy: compress after this handler.
   */
  contentSecurity?: ContentSecurity;
  /**
   * Who may show the site in a frame beside the site itself, a list of CSP sources: `["https://partner.example.com"]`. With or without
   * the full policy (`contentSecurity`). The admin's preview pane needs nothing here. A `Content-Security-Policy` that the app sets on a
   * response itself wins: it stands in place of `contentSecurity`, and of this too when it has a `frame-ancestors`.
   */
  frameAncestors?: readonly string[];
  /**
   * The most a page view may take, in milliseconds, from the request to its answer: every read the page's server
   * functions make (its site, its resolve, the page's own reads), with every attempt and retry, shares it. When it
   * runs out, reads fail with a `DeadlineError` (`unavailable`/`deadline`), late reads fail at once, and the page's
   * error answer gets only what is left. Default 10 000 (`DEFAULT_DEADLINE_MS`); 0 turns it off. Preview's routes and
   * stream, the revalidate endpoint, statistics and change feeds aren't page views and aren't limited by it. A server
   * function that needs a client without the limit uses `client.withDeadline(null)`. In development the limit covers a
   * cold start's first compile as well; raise it if needed.
   */
  deadlineMs?: number;
  /**
   * The signed-in visitor a request reads for (docs/spec/07-frontend.md#members-only-content), from the app's own
   * sign-in: the visitor's visibility groups (`{ groups }`, or `{ groups: [] }` for one in no group; the client needs a
   * read token holding them), or `null`/`undefined` for a visitor who isn't signed in (public content only, never the
   * read token's groups). It is asked once per request, before the page cache, also when a preview cookie is present
   * (a valid preview still reads its token's stack; the hook's answer is what the page reads as when the token is
   * refused, and narrows how the response may be cached). A signed-in visitor's request neither reads from nor fills
   * the shared page cache, and its answer is `private, max-age=0` unless already `private` or `no-store` (and
   * `no-store` for an error page). Its answer reaches `loadPage` and `withRequest` of that request unless they name a
   * visitor themselves. If the hook throws, the answer is 500 with `no-store` and the protective headers, never the
   * cached public page.
   */
  visitor?: (request: Request) => Visitor | null | undefined | Promise<Visitor | null | undefined>;
  /** A fetch implementation for the preview check (and the handler's preview routes). Defaults to the global `fetch`. */
  fetch?: typeof fetch;
}

/**
 * Wraps the app's request handler (the server entry's `fetch`): the preview routes, the revalidate endpoint, the
 * statistics' collect endpoint, then the page cache for everything else (requests in preview bypass it). Mount it in src/server.ts:
 *
 * ```ts
 * import handler, { createServerEntry } from "@tanstack/react-start/server-entry";
 * import { aroniaHandler } from "@aronia-cms/tanstack-start/server";
 * const aronia = aroniaHandler();
 * export default createServerEntry({ fetch: (request) => aronia(request, (r) => handler.fetch(r)) });
 * ```
 */
export function aroniaHandler(options: AroniaHandlerOptions = {}): (request: Request, next: (request: Request) => Response | Promise<Response>) => Promise<Response> {
  const configuredSecret = () => options.revalidateSecret ?? env("ARONIA_REVALIDATE_SECRET");
  const deadlineMs = options.deadlineMs ?? DEFAULT_DEADLINE_MS;
  if (!Number.isFinite(deadlineMs) || deadlineMs < 0) {
    throw new TypeError(`deadlineMs must be a number of milliseconds, 0 or more; it is ${String(deadlineMs)}.`);
  }
  // A front end that isn't told where its CMS is doesn't start, and nor does one with a source that isn't one.
  const cmsAddress = options.baseUrl ?? handlerUrl();
  const frameAncestors = checkedFrameAncestors(options.frameAncestors);
  const allow = options.contentSecurity;
  const development = isDevelopment();
  if (allow) contentSecurityPolicy(allow);
  const maxTags = options.maxTags ?? 200;
  const tagHeader = options.tagHeader ?? "Cache-Tag";
  const cache = options.cache === undefined
    ? (configuredSecret() && !isDevelopment()
      ? createTagCache({ maxTags, tagHeader, ...(options.site !== undefined ? { site: options.site } : {}) })
      : null)
    : options.cache;
  // The cache is off by default without a revalidate secret, outside development: say so once, at the first request, so a
  // deployment that forgot the secret doesn't look healthy while rendering every request. `cache: null` silences it.
  const warnedDefaultOff = options.cache === undefined && cache === null && !isDevelopment();
  let warnedNoCache = false;
  const revalidatePath = options.revalidatePath ?? "/__aronia/revalidate";
  let revalidate: ((request: Request) => Promise<Response>) | null = null;
  let revalidateSecret: string | undefined;
  const collector = options.statistics === false ? null : createCollector({ url: () => cmsAddress, token: () => env("ARONIA_STATISTICS_TOKEN") });
  /**
   * Caps a response's tag header on the way out (server functions merge the full set until the end), drops the site and entry
   * headers, and takes an error out of shared caches: a render can fail after its reads set the page's `Cache-Control`.
   */
  const capped = (rendered: Response): Response => {
    const response = uncachedError(rendered);
    const bound = response.headers.get(SITE_HEADER)?.trim() || options.site;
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
  let warnedNoNonce = false;
  let warnedEncoded = false;
  /** Renders a page with its own inline scripts named by hash, for its policy. Development allows any, so nothing is read there. */
  const renderSecured = async (request: Request, app: (request: Request) => Response | Promise<Response>): Promise<Response> => {
    const post = currentFormPost();
    const next = post === null ? app : async (r: Request): Promise<Response> => atPostedPage(await app(r), post, allow ? nonces.getStore() : undefined);
    if (!allow || development) return next(request);
    const nonce = crypto.randomUUID().replaceAll("-", "");
    const response = await nonces.run(nonce, async () => next(request));
    if (!isHtml(response)) return response;
    if (response.body === null) {
      if (request.method !== "HEAD" || isEncoded(response) || response.headers.has("Content-Security-Policy")) return response;
      // The page's scripts can't be listed without its body. A shared cache may update the page it keeps from a HEAD's answer
      // (RFC 9111, 4.3.5), and a policy without them would block them there, so this answer has none and isn't stored.
      const headers = new Headers(response.headers);
      headers.set("Cache-Control", "no-store");
      headers.set(SCRIPTS_HEADER, UNREAD);
      return new Response(null, { status: response.status, statusText: response.statusText, headers });
    }
    if (isEncoded(response)) {
      if (!warnedEncoded) {
        warnedEncoded = true;
        (globalThis as { console?: { warn(...data: unknown[]): void } }).console?.warn(
          "Aronia: a page came to aroniaHandler compressed (Content-Encoding), so its scripts can't be listed and it is sent without contentSecurity's policy. Compress after the handler instead, in the server or the proxy.",
        );
      }
      return response;
    }
    const { html, hashes } = await nonces.run(nonce, async () => hashScripts(await response.text(), nonce));
    if (hashes.length === 0 && !warnedNoNonce && html.includes("$_TSR")) {
      warnedNoNonce = true;
      (globalThis as { console?: { warn(...data: unknown[]): void } }).console?.warn(
        "Aronia: the pages' own scripts are blocked by their Content-Security-Policy. Give the router its nonce: createRouter({ ssr: routerNonce(), … }), with routerNonce from @aronia-cms/tanstack-start.",
      );
    }
    const headers = new Headers(response.headers);
    headers.delete("Content-Length");
    if (hashes.length > 0) headers.set(SCRIPTS_HEADER, hashes.join(" "));
    return new Response(html, { status: response.status, statusText: response.statusText, headers });
  };
  /** The protective headers, put on last: they depend on the request, and the page may come from the cache. */
  const secured = async (request: Request, rendered: Response, inPreview: boolean, preview: CheckedPreview | null = null): Promise<Response> => {
    const headers = new Headers(rendered.headers);
    const named = headers.get(ADMIN_HEADER);
    const listed = headers.get(SCRIPTS_HEADER);
    const scriptHashes = listed === null || listed === UNREAD ? [] : listed.split(" ");
    headers.delete(ADMIN_HEADER);
    headers.delete(SCRIPTS_HEADER);
    let adminOrigin = named === "none" ? null : named;
    if (named === null && inPreview && isHtml(rendered)) {
      // A page that read nothing for its request (an error before it could): whose pane this is comes from the
      // preview session the handler checked (null when the token was refused).
      adminOrigin = preview?.session.adminOrigin ?? null;
    }
    // The scripts of an encoded page, or of one only its headers were asked for, aren't known, and a policy without them would block them.
    let policy = allow && (development || !(isEncoded(rendered) || listed === UNREAD)) ? contentSecurityPolicy(allow, { scriptHashes, development }) : null;
    const local = policy === null ? null : localImages(request.url, cmsAddress);
    if (policy !== null && local !== null) policy = withImagesFrom(policy, local);
    secureHeaders(headers, { policy, frameAncestors, adminOrigin });
    return new Response(rendered.body, { status: rendered.status, statusText: rendered.statusText, headers });
  };
  const visitorHook = options.visitor;
  const forms = options.forms;
  let formEndpoint: ((request: Request) => Promise<Response | null>) | null = null;
  // The app's handler per request, so a form post's re-render of a page uses its own request's app, never
  // another request's that started meanwhile.
  const nextFor = new WeakMap<Request, (request: Request) => Response | Promise<Response>>();
  const handle = async (request: Request, next: (request: Request) => Response | Promise<Response>): Promise<Response> => {
    nextFor.set(request, next);
    if (warnedDefaultOff && !warnedNoCache) {
      warnedNoCache = true;
      (globalThis as { console?: { warn(...data: unknown[]): void } }).console?.warn(
        "Aronia: the page cache is off because ARONIA_REVALIDATE_SECRET isn't set, so every request renders the page again. Configure a revalidate webhook to turn it on, or pass cache: null to silence this.",
      );
    }
    if (formEndpoint !== null) {
      const answered = await formEndpoint(request);
      if (answered !== null) return answered;
    }
    const preview = await handlePreviewRequest(request, {
      baseUrl: cmsAddress,
      ...(options.previewPath ? { basePath: options.previewPath } : {}),
      ...(options.secureCookie !== undefined ? { secureCookie: options.secureCookie } : {}),
      ...(options.fetch ? { fetch: options.fetch } : {}),
      ...(options.publicOrigins !== undefined ? { publicOrigins: options.publicOrigins } : {}),
    });
    if (preview) return preview;
    const publicUrl = new URL(request.url);
    if (publicUrl.pathname === revalidatePath) {
      const secret = configuredSecret();
      if (!secret) return new Response("Revalidation isn't configured (ARONIA_REVALIDATE_SECRET).", { status: 404 });
      if (!revalidate || revalidateSecret !== secret) {
        revalidateSecret = secret;
        revalidate = createRevalidateHandler({
          secret,
          purge: async (tags) => {
            // Before the cache purge: a render after it must not join a read that began before it.
            forgetReads();
            cache?.purge(tags);
            await options.purge?.(tags);
          },
        });
      }
      return revalidate(request);
    }
    // Requests in preview never touch the cache (their responses are private, no-store anyway).
    const inPreview = previewTokenOfRequest(request) !== null;
    const site = options.site ?? null;
    const collected = await collector?.handle(request, { publicUrl, site: async () => site, preview: inPreview });
    if (collected) return collected;
    /** A failure before the page renders: the protective headers, `no-store` and a short HTML body. */
    const failure = (message: string, error: unknown): Promise<Response> => {
      const { console } = globalThis as { console?: { error(...data: unknown[]): void } };
      console?.error(message, error);
      const body = new Response(
        "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>Something went wrong</title></head><body><h1>Something went wrong</h1></body></html>",
        { status: 500, headers: { "Content-Type": "text/html; charset=utf-8", "Cache-Control": "no-store" } },
      );
      return secured(request, capped(body), inPreview, null);
    };
    // The page view starts here, so the time its visitor hook takes counts too.
    const deadline = deadlineMs > 0 ? Date.now() + Math.min(deadlineMs, MAX_TIMER_MS) : null;
    // A visitor the hook names is read for privately: their request neither reads from nor fills the shared page cache.
    // The hook is always asked, even with a preview cookie: a valid preview still reads its token's stack, while the
    // hook's answer is what the page reads as when the token is refused and narrows how the answer may be cached.
    let visitor: Visitor | null = null;
    if (visitorHook) {
      try {
        visitor = (await visitorHook(request)) ?? null;
      } catch (error) {
        return failure("Aronia: the visitor hook failed.", error);
      }
    }
    const signedIn = visitor !== null;
    /** The page with the shortest limit set while it was made on its `Cache-Control`, before the page cache sees it. */
    const renderLimited = async (r: Request): Promise<Response> => {
      const response = await renderSecured(r, next);
      const { limit } = pageViews.getStore()!;
      // The headers are final from here (a streaming page sends them now).
      limit.close();
      return limit.applyTo(response);
    };
    // The handler's site option reaches the cache's own budget as the site header, as withRequest's resolved site does.
    const render = options.site === undefined
      ? renderLimited
      : async (r: Request): Promise<Response> => {
        const response = await renderLimited(r);
        if (response.headers.has(SITE_HEADER)) return response;
        const headers = new Headers(response.headers);
        headers.set(SITE_HEADER, options.site!);
        return new Response(response.body, { status: response.status, statusText: response.statusText, headers });
      };
    // The request's preview, checked once for the whole request: undefined until checked, null when refused or out of
    // preview, the session when valid. A server function uses it from the page view instead of asking again.
    const view: PageView = { limit: createPageCacheLimit(), deadline, visitor, preview: inPreview ? undefined : null };
    return await pageViews.run(view, async () => {
      if (inPreview) {
        try {
          view.preview = await previewSessionOfRequest(request, {
            baseUrl: cmsAddress,
            ...(options.fetch ? { fetch: options.fetch } : {}),
            ...(deadline === null ? {} : { timeoutMs: Math.max(1, deadline - Date.now()) }),
          });
        } catch (error) {
          return failure("Aronia: checking the preview token failed.", error);
        }
      }
      // A request with the sent cookie or the form's query parameter never reads from or fills the page cache, and
      // neither does the page drawn again after a plain post.
      const formBypass = bypassesPageCacheForForm(request) || currentFormPost() !== null;
      // Every server function this request runs shares the page view's deadline, visitor and preview.
      const response = cache && !inPreview && !signedIn && !formBypass ? await cache.handle(request, render, { deadline }) : await render(request);
      // Outside the cache, so a page it answers counts too.
      collector?.page(request, response, { publicUrl, site, preview: inPreview });
      // The final answer's cacheability:
      // - a valid preview is always private, no-store;
      // - a request with a refused preview cookie is never public: at least private, max-age=0;
      // - a signed-in visitor's answer is private, max-age=0 unless already private or no-store;
      // - an error page (500, 503, …) is no-store.
      const finalCache = (rendered: Response): Response => {
        const current = rendered.headers.get("Cache-Control");
        const noStore = /\bno-store\b/i.test(current ?? "");
        const isPrivate = noStore || /\bprivate\b/i.test(current ?? "");
        const isError = rendered.status >= 400 && rendered.status !== 404 && rendered.status !== 410;
        if (formBypass) {
          // A page whose state comes from a form post, sent cookie or query parameter is never cached or tagged.
          const headers = new Headers(rendered.headers);
          headers.delete(tagHeader);
          headers.delete("Cache-Tag");
          headers.set("Cache-Control", "no-store");
          return new Response(rendered.body, { status: rendered.status, statusText: rendered.statusText, headers });
        }
        let wanted: string | null = null;
        if (inPreview) {
          if (view.preview != null) wanted = "private, no-store";
          else if (isError) wanted = noStore ? null : "no-store";
          else if (!noStore) wanted = "private, max-age=0";
        } else if (signedIn) {
          if (isError) wanted = noStore ? null : "no-store";
          else if (!isPrivate) wanted = "private, max-age=0";
        } else if (isError && !noStore) {
          wanted = "no-store";
        }
        if (wanted === null) return rendered;
        const headers = new Headers(rendered.headers);
        headers.set("Cache-Control", wanted);
        return new Response(rendered.body, { status: rendered.status, statusText: rendered.statusText, headers });
      };
      return secured(request, capped(finalCache(response)), inPreview, view.preview ?? null);
    });
  };
  if (forms !== undefined) {
    const formSite = forms.site ?? options.site;
    formEndpoint = createFormEndpoint({
      cmsUrl: () => cmsAddress,
      ...(options.fetch ? { fetch: options.fetch } : {}),
      token: forms.token ?? (() => env("ARONIA_FORMS_TOKEN")),
      ...(formSite !== undefined ? { site: formSite } : {}),
      tagHeader,
      visitorAddress: forms.visitorAddress,
      ...(visitorHook
        ? {
            visitorGroups: async (request: Request) => {
              const visitor = await visitorHook(request);
              return visitor === null || visitor === undefined ? null : [...visitor.groups];
            },
          }
        : {}),
      previewToken: async (request: Request) => {
        // Null for a token that stopped working. A check that fails throws, and the endpoint then sends nothing.
        const checked = await previewSessionOfRequest(request, {
          baseUrl: cmsAddress,
          ...(options.fetch ? { fetch: options.fetch } : {}),
        });
        return checked === null ? null : { token: checked.token, site: checked.session.site };
      },
      renderPage: (request, post) => {
        const app = nextFor.get(request);
        if (app === undefined) throw new Error("The form's page has no app handler to render with.");
        return withFormPost(post, () => handle(formRequest(request, post.page), app));
      },
      ...(forms.messages !== undefined ? { messages: forms.messages } : {}),
      ...(forms.timeoutMs !== undefined ? { timeoutMs: forms.timeoutMs } : {}),
      ...(forms.path !== undefined ? { path: forms.path } : {}),
      ...(options.publicOrigins !== undefined ? { publicOrigins: options.publicOrigins } : {}),
    });
  }
  return handle;
}

/**
 * The posted page drawn again, with a script that gives the browser the page's own address before the router starts. The
 * answer's address is the form's (`/__aronia/form`), where the router would draw its not-found page over the answers and errors.
 * With `contentSecurity` the script has the render's nonce, so its hash is in the policy as the router's own scripts' are.
 */
async function atPostedPage(response: Response, post: FormPost, nonce: string | undefined): Promise<Response> {
  if (!isHtml(response) || response.body === null || isEncoded(response)) return response;
  const page = JSON.stringify(post.page).replace(/[<\u2028\u2029]/g, (c) => `\\u${c.charCodeAt(0).toString(16).padStart(4, "0")}`);
  const script = `<script${nonce === undefined ? "" : ` nonce="${nonce}"`}>history.replaceState(null,"",${page});document.currentScript.remove()</script>`;
  const html = (await response.text()).replace(/<head(?:\s[^>]*)?>/i, (head) => head + script);
  const headers = new Headers(response.headers);
  headers.delete("Content-Length");
  return new Response(html, { status: response.status, statusText: response.statusText, headers });
}

/**
 * The inner GET for the posted page drawn again: the visitor's cookies (preview included) and headers, no body, and
 * the original request's address, context and signal where the server gives them.
 */
function formRequest(request: Request, page: string): Request {
  const url = new URL(page, request.url);
  const headers = new Headers();
  for (const [name, value] of request.headers) {
    const lower = name.toLowerCase();
    if (lower === "content-type" || lower === "content-length" || lower === "origin" || lower === "host"
      || lower === "referer" || lower === "accept-encoding" || (lower.startsWith("sec-fetch-") && lower !== "sec-fetch-dest")) continue;
    headers.set(name, value);
  }
  headers.set("accept", "text/html,application/xhtml+xml");
  // The preview the post was sent in, which its Referer or its frame named.
  const slot = requestedPreviewSlot(request);
  if (slot !== null) headers.set(PREVIEW_SLOT_HEADER, slot);
  const inner = new Request(url, { method: "GET", headers, signal: request.signal });
  const source = request as Request & { ip?: unknown; context?: unknown };
  for (const name of ["ip", "context"] as const) {
    if (name in source && source[name] !== undefined) {
      Object.defineProperty(inner, name, { value: source[name], enumerable: true, configurable: true });
    }
  }
  return inner;
}

export { bypassesPageCacheForForm, currentFormPost, formStateOf } from "./forms.js";
export type { FormContext, FormPost, FormState } from "./forms.js";

/** `ARONIA_URL`, asked for as the server starts; the client, which may have the address from elsewhere, isn't loaded then. */
function handlerUrl(): string {
  try {
    return aroniaUrl();
  } catch (error) {
    throw new Error(`${(error as Error).message} An app that gives its client the address another way passes it here too: aroniaHandler({ baseUrl: cms.baseUrl }).`);
  }
}

function isEncoded(response: Response): boolean {
  return response.headers.has("Content-Encoding");
}

function isHtml(response: Response): boolean {
  return /^text\/html\b/i.test(response.headers.get("Content-Type") ?? "");
}
