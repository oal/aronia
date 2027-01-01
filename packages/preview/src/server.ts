// The server half of preview (docs/spec/07-frontend.md#preview), framework-free: Request in, Response out.
//
//   GET  {base}?path=/en/news/hello[&locale=nb]#token=arp_…  the bootstrap page: a tiny script posts the fragment's token
//                                                (and the locale, for a site with a host per locale)
//   POST {base}                                  checks the token with the CMS (GET /api/query/v1/preview), sets an
//                                                HttpOnly, Secure, SameSite=None, Partitioned cookie that expires
//                                                with the token (and the admin's origin, when the link named it and
//                                                the CMS confirms it), and redirects to the same-origin relative path
//   GET  {base}/exit?path=/…[&slot=…]            clears the cookie and redirects
//   GET  {base}/stream[?slot=…]                  proxies the CMS's preview event stream with the cookie's token
//
// The token travels in the fragment (never sent to servers or logged), then only in the HttpOnly cookie. Every
// response is `private, no-store`.
//
// Slots (M14-A): cookies are per browser partition, not per frame, so two admin tabs previewing different layers on the
// same site would overwrite one cookie. The admin's pane names a slot (`&slot=` in the fragment, random per pane): its
// token and admin origin go into that slot's cookies (`aronia_preview_s_{slot}`, `aronia_preview_admin_s_{slot}`), and
// every request the frame makes names its slot (M14-A2): the first load's redirect and full-page loads with the
// `aronia_slot` query parameter, fetches with the `aronia-preview-slot` header, the stream with `?slot=` (the overlay and
// the bridge add them, from the slot the bootstrap left in the frame's sessionStorage, which is per tab). A readable
// selector cookie (`aronia_preview_slot`) is only the fallback for a load nothing named. Entering a slot expires the
// oldest slots' cookies beyond eight. A link without a slot (a new tab, a shared link) gets a random slot from the
// bootstrap, so its preview is that tab's only; the plain cookies are for a client that posts none.

export { isProbeHost } from "@aronia-cms/client";
import { AroniaError, QUERY_API_PATH, isAroniaError, isProbeHost, localeFromHost, localeFromPath, redirectLocation, toProblem, type SiteOrigin } from "@aronia-cms/client";
import {
  PREVIEW_ADMIN_COOKIE,
  PREVIEW_COOKIE,
  PREVIEW_LOCALE_HEADER,
  PREVIEW_LOCALE_PARAM,
  PREVIEW_SLOT_COOKIE,
  PREVIEW_SLOT_HEADER,
  PREVIEW_SLOT_PARAM,
  PREVIEW_SLOT_STORAGE,
  PREVIEW_SLOT_WINDOW_NAME,
  isPreviewLocale,
  isPreviewSlot,
  slotAdminCookieName,
  slotCookieName,
} from "./slot.js";

export {
  PREVIEW_ADMIN_COOKIE,
  PREVIEW_COOKIE,
  PREVIEW_LOCALE_HEADER,
  PREVIEW_LOCALE_PARAM,
  PREVIEW_SLOT_COOKIE,
  PREVIEW_SLOT_HEADER,
  PREVIEW_SLOT_PARAM,
  PREVIEW_SLOT_STORAGE,
  PREVIEW_SLOT_WINDOW_NAME,
  isPreviewLocale,
  isPreviewSlot,
  slotAdminCookieName,
  slotCookieName,
};

/** Where the adapter mounts preview's routes. */
export const PREVIEW_PATH = "/__aronia/preview";

/**
 * What a preview token shows: its site, its stack (shared drafts, then changesets), when it expires, and the admin's
 * origin when the page runs in the admin's preview pane.
 */
export interface PreviewSession {
  kind: "preview";
  site: string;
  changesets: string[];
  shared: boolean;
  /**
   * Whether the token reads what is published only, as a preview (M24: the before side of a changeset compared on its
   * pages). Optional: an older CMS doesn't send it, and an adapter that doesn't know it previews the same pages.
   */
  published?: boolean;
  /**
   * A published changeset's version overlay the token reads (M24-B): the changeset and the side, `before` (the versions it
   * replaced) or `after` (the versions it published). Optional: an older CMS doesn't send it, and an adapter that doesn't
   * know it previews the same pages, since reads go by the token.
   */
  versions?: PreviewVersions;
  /**
   * Which events of the stack there were when the session was checked, before the page's content was read. The bridge
   * gives it to its stream, which says whether there have been others since. Opaque. Optional: an older CMS doesn't send it.
   */
  cursor?: string;
  expiresAt: string | null;
  /**
   * The admin's origin (`https://cms.example.com`): from `checkPreviewToken`, the one the CMS serves its admin at (its
   * configuration); from `previewSessionOf`, that origin only when the preview link named it too (the admin's pane
   * does), else null. The overlay talks to this origin only.
   */
  adminOrigin?: string | null;
}

/** A published changeset and the side of it a version overlay reads (M24-B). */
export interface PreviewVersions {
  changeset: string;
  side: "before" | "after";
}

export interface PreviewOptions {
  /** The CMS host's base URL (`ARONIA_URL`). */
  baseUrl: string;
  /** Where preview's routes are mounted. Default `/__aronia/preview`. */
  basePath?: string;
  /** Mark the cookie Secure (and SameSite=None, Partitioned). Default true; browsers treat http://localhost as secure. */
  secureCookie?: boolean;
  /** A fetch implementation. Defaults to the global `fetch`. */
  fetch?: typeof fetch;
  /** How long the CMS may take to answer the token check, or to start the stream, in milliseconds. Default 10 000, as the client's. */
  timeoutMs?: number;
  /**
   * The site's own public origins (`https://www.example.com`), for a server behind a proxy whose request URL is an
   * internal address. `X-Forwarded-Host` is never trusted.
   */
  publicOrigins?: readonly string[];
}

const DEFAULT_TIMEOUT_MS = 10_000;

/** The most bytes an entering POST may hold: a token, an origin and a path (`Aronia.Razor` has the same limit). */
const MAX_ENTRY_BYTES = 16 * 1024;

const NO_STORE = "private, no-store";

function cookieValue(cookieHeader: string | null | undefined, name: string): string | null {
  if (!cookieHeader) return null;
  for (const part of cookieHeader.split(";")) {
    const eq = part.indexOf("=");
    if (eq > 0 && part.slice(0, eq).trim() === name) {
      try {
        return decodeURIComponent(part.slice(eq + 1).trim());
      } catch {
        return null;
      }
    }
  }
  return null;
}

/**
 * The slot a request reads: `slot` when given (the slot the request named), else the selector cookie's (unless
 * `selector` is false: a request that isn't a frame's), when that slot has a token; else null (the plain cookies).
 */
export function previewSlotFrom(cookieHeader: string | null | undefined, slot?: string | null, selector = true): string | null {
  const named = slot ?? (selector ? cookieValue(cookieHeader, PREVIEW_SLOT_COOKIE) : null);
  return isPreviewSlot(named) && isPreviewToken(cookieValue(cookieHeader, slotCookieName(named))) ? named : null;
}

/**
 * The preview token in a `Cookie` header, or null: the selected slot's (or `slot`'s, when given) when it has one, else
 * the plain cookie's.
 */
export function previewTokenFrom(cookieHeader: string | null | undefined, slot?: string | null, selector = true): string | null {
  const selected = previewSlotFrom(cookieHeader, slot, selector);
  const value = cookieValue(cookieHeader, selected !== null ? slotCookieName(selected) : PREVIEW_COOKIE);
  return isPreviewToken(value) ? value : null;
}

/** An origin (`https://cms.example.com`, `http://localhost:5180`) as the browser writes it, or null for anything else. */
export function normalizeOrigin(value: unknown): string | null {
  if (typeof value !== "string" || value.length === 0 || value.length > 512) return null;
  let url: URL;
  try {
    url = new URL(value);
  } catch {
    return null;
  }
  if ((url.protocol !== "https:" && url.protocol !== "http:") || url.origin === "null") return null;
  // An origin only: no path, query, fragment or user info.
  return value.replace(/\/$/, "") === url.origin ? url.origin : null;
}

/** Whether a value looks like a preview token (`arp_` and URL-safe characters). */
export function isPreviewToken(value: unknown): value is string {
  return typeof value === "string" && /^arp_[A-Za-z0-9_-]{8,200}$/.test(value);
}

/**
 * A same-origin relative path to redirect to: starts with one `/`, no scheme, host, backslash, control character or dot
 * segment (`isLocalPath`), else `/`.
 */
export function safeRedirectPath(value: unknown): string {
  return typeof value === "string" && value.length <= 2048 && isLocalPath(value) ? value : "/";
}

/**
 * Whether a text is a path on whatever origin it is read against, and stays one when a URL parser normalizes it: a dot
 * segment (`.`, `..`, their `%2e` forms) is taken out there, which leaves `//host` of `/.//host`. No page has one.
 */
function isLocalPath(value: string): boolean {
  return value.startsWith("/") && !value.startsWith("//") && !/[\\\u0000-\u001f\u007f]/.test(value) && !/^[^?#]*\/(?:\.|%2e){1,2}(?:[/?#]|$)/i.test(value);
}

/** Asks the CMS what a preview token shows. Throws `AroniaError` (`unauthenticated`) for an unknown, expired or revoked token. */
export async function checkPreviewToken(token: string, options: Pick<PreviewOptions, "baseUrl" | "fetch" | "timeoutMs">): Promise<PreviewSession> {
  const fetcher = options.fetch ?? fetch;
  const timeoutMs = options.timeoutMs ?? DEFAULT_TIMEOUT_MS;
  const timeout = AbortSignal.timeout(timeoutMs);
  let response: Response;
  let text: string;
  try {
    response = await fetcher(`${options.baseUrl.replace(/\/+$/, "")}${QUERY_API_PATH}/preview`, {
      headers: { Authorization: `Bearer ${token}`, Accept: "application/json" },
      cache: "no-store",
      signal: timeout,
    });
    text = await response.text();
  } catch (error) {
    if (!timeout.aborted) throw error;
    throw new AroniaError(
      {
        title: "The Aronia host didn't answer in time",
        status: 0,
        code: "unavailable",
        reason: "timeout",
        detail: `The preview check got no answer within ${timeoutMs} ms.`,
        hint: "Check that the host is running and that ARONIA_URL points at it.",
        fix: null,
        errors: [],
      },
      { cause: error },
    );
  }
  let body: unknown = null;
  try {
    body = text.length > 0 ? JSON.parse(text) : null;
  } catch {
    body = null;
  }
  if (!response.ok) throw new AroniaError(toProblem(response.status, body));
  const session = body as Partial<PreviewSession> | null;
  if (session?.kind !== "preview" || typeof session.site !== "string") {
    throw new AroniaError(toProblem(502, { code: "internal", reason: "badResponse", title: "The preview check returned something else." }));
  }
  return {
    kind: "preview",
    site: session.site,
    changesets: session.changesets ?? [],
    shared: session.shared === true,
    ...(session.published === true ? { published: true } : {}),
    ...(versionsOf(session.versions) ?? {}),
    ...(typeof session.cursor === "string" && session.cursor !== "" ? { cursor: session.cursor } : {}),
    expiresAt: session.expiresAt ?? null,
    adminOrigin: normalizeOrigin(session.adminOrigin),
  };
}

function versionsOf(value: unknown): { versions: PreviewVersions } | null {
  if (typeof value !== "object" || value === null) return null;
  const { changeset, side } = value as Record<string, unknown>;
  return typeof changeset === "string" && (side === "before" || side === "after") ? { versions: { changeset, side } } : null;
}

function cookie(name: string, value: string, expiresAt: string | null, options: Pick<PreviewOptions, "secureCookie">, httpOnly = true): string {
  const parts = [`${name}=${encodeURIComponent(value)}`, "Path=/", ...(httpOnly ? ["HttpOnly"] : [])];
  if (options.secureCookie ?? true) parts.push("Secure", "SameSite=None", "Partitioned");
  else parts.push("SameSite=Lax");
  if (expiresAt) parts.push(`Expires=${new Date(expiresAt).toUTCString()}`);
  return parts.join("; ");
}

function clearCookie(name: string, options: Pick<PreviewOptions, "secureCookie">, httpOnly = true): string {
  const secure = options.secureCookie ?? true;
  return [`${name}=`, "Path=/", ...(httpOnly ? ["HttpOnly"] : []), ...(secure ? ["Secure", "SameSite=None", "Partitioned"] : ["SameSite=Lax"]), "Max-Age=0"].join("; ");
}

/** The `Set-Cookie` value that stores the token until it expires (never longer). */
export function previewCookie(token: string, expiresAt: string | null, options: Pick<PreviewOptions, "secureCookie"> = {}): string {
  return cookie(PREVIEW_COOKIE, token, expiresAt, options);
}

/** The `Set-Cookie` value that removes the token. */
export function clearPreviewCookie(options: Pick<PreviewOptions, "secureCookie"> = {}): string {
  return clearCookie(PREVIEW_COOKIE, options);
}

/**
 * The bootstrap page's script: posts the fragment's token, the admin's origin when the link names one (`&admin=`, the
 * admin's preview pane), the pane's slot (`&slot=`) and the path to go to, to the adapter route as a form. A link
 * without a slot (Open in a new tab, a shared link) gets a random one, so the preview is that tab's only: the site in
 * any other tab shows what is published. It leaves the slot and the cookie flavour in the tab's sessionStorage for the
 * overlay and the bridge, and in the frame's `window.name` (prefixed `aronia:preview=`, unless the frame has a name of its
 * own), since two frames of one site in one tab share the sessionStorage (M24). `&static=1` (M24) marks a picture of the
 * page: kept in the slot state, it tells the bridge and the overlay to stay away.
 */
export function bootstrapScript(basePath: string = PREVIEW_PATH, secureCookie = true): string {
  return `(function(){var h=location.hash,m=/(?:^#|&)token=(arp_[A-Za-z0-9_-]+)/.exec(h),a=/(?:^#|&)admin=([^&]{1,600})/.exec(h),s=/(?:^#|&)slot=([A-Za-z0-9]{8,32})(?:&|$)/.exec(h),t=/(?:^#|&)static=1(?:&|$)/.test(h),r=/(?:^#|&)compare=1(?:&|$)/.test(h);history.replaceState(null,"",location.pathname+location.search);` +
    `var id=s?s[1]:"";if(!id){var c="ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789",b=new Uint8Array(16);crypto.getRandomValues(b);for(var i=0;i<16;i++)id+=c.charAt(b[i]%62);}` +
    `if(!m){document.body.textContent="This preview link has no token.";return;}` +
    `var q=new URLSearchParams(location.search),l=q.get("locale")||"";if(!/^[A-Za-z0-9-]{1,35}$/.test(l))l="";` +
    `var st=JSON.stringify(t?{slot:id,secure:${secureCookie ? "true" : "false"},locale:l||null,static:true}:r?{slot:id,secure:${secureCookie ? "true" : "false"},locale:l||null,compare:true}:{slot:id,secure:${secureCookie ? "true" : "false"},locale:l||null});try{sessionStorage.setItem(${JSON.stringify(PREVIEW_SLOT_STORAGE)},st);}catch(e){}` +
    // Per frame (M24): two frames of one site in one tab share its sessionStorage; window.name is the frame's own. A name
    // the site gave the frame (not ours) is left alone, and that frame reads sessionStorage as before.
    `try{var w=window.name;if(!w||w.indexOf(${JSON.stringify(PREVIEW_SLOT_WINDOW_NAME)})===0)window.name=${JSON.stringify(PREVIEW_SLOT_WINDOW_NAME)}+st;}catch(e){}` +
    `var f=document.createElement("form");f.method="post";f.action=${JSON.stringify(basePath)};` +
    `var o="";try{o=a?decodeURIComponent(a[1]):"";}catch(e){}` +
    `[["token",m[1]],["admin",o],["slot",id],["path",q.get("path")||"/"],["locale",l]].forEach(function(p){var i=document.createElement("input");i.type="hidden";i.name=p[0];i.value=p[1];f.appendChild(i);});` +
    `document.body.appendChild(f);f.submit();})();`;
}

async function sha256Base64(text: string): Promise<string> {
  const digest = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(text));
  let binary = "";
  for (const b of new Uint8Array(digest)) binary += String.fromCharCode(b);
  return btoa(binary);
}

/** The bootstrap page, with a Content-Security-Policy that allows exactly its script. */
export async function bootstrapPage(basePath: string = PREVIEW_PATH, secureCookie = true): Promise<Response> {
  const script = bootstrapScript(basePath, secureCookie);
  const html = `<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="robots" content="noindex"><title>Opening preview…</title></head><body><p>Opening preview…</p><script>${script}</script></body></html>`;
  return new Response(html, {
    headers: {
      "Content-Type": "text/html; charset=utf-8",
      "Cache-Control": NO_STORE,
      "Referrer-Policy": "no-referrer",
      "Content-Security-Policy": `default-src 'none'; script-src 'sha256-${await sha256Base64(script)}'; form-action 'self'`,
    },
  });
}

function problemResponse(status: number, detail: string): Response {
  return new Response(JSON.stringify({ title: "Preview refused", status, detail }), {
    status,
    headers: { "Content-Type": "application/problem+json", "Cache-Control": NO_STORE },
  });
}

function redirect(location: string, cookies: readonly string[]): Response {
  const headers = new Headers({ Location: location, "Cache-Control": NO_STORE });
  for (const c of cookies) headers.append("Set-Cookie", c);
  return new Response(null, { status: 303, headers });
}

interface Entry {
  token: unknown;
  path: unknown;
  admin: unknown;
  slot: unknown;
  locale: unknown;
}

/** A request's body as text, or null when it is longer than an entering POST may be: it is read no further then. */
async function readBody(request: Request): Promise<string | null> {
  if (Number(request.headers.get("content-length") ?? "0") > MAX_ENTRY_BYTES) return null;
  if (request.body === null) return "";
  const reader = request.body.getReader();
  const decoder = new TextDecoder();
  let text = "";
  let length = 0;
  for (;;) {
    const { done, value } = await reader.read();
    if (done) return text + decoder.decode();
    length += value.byteLength;
    if (length > MAX_ENTRY_BYTES) {
      reader.cancel().catch(() => {});
      return null;
    }
    text += decoder.decode(value, { stream: true });
  }
}

async function readEntry(request: Request): Promise<Entry | null> {
  const text = await readBody(request);
  if (text === null) return null;
  const type = request.headers.get("content-type") ?? "";
  if (type.includes("application/json")) {
    let body: Partial<Entry> | null = null;
    try {
      body = JSON.parse(text) as Partial<Entry> | null;
    } catch {
      body = null;
    }
    return { token: body?.token, path: body?.path, admin: body?.admin, slot: body?.slot, locale: body?.locale };
  }
  const form = new URLSearchParams(text);
  return { token: form.get("token"), path: form.get("path"), admin: form.get("admin"), slot: form.get("slot"), locale: form.get("locale") };
}

/** An http(s) origin as a browser serializes it (`https://www.example.com`), or null for anything else. */
function sameOriginOf(value: string): string | null {
  let url: URL;
  try {
    url = new URL(value);
  } catch {
    return null;
  }
  if (url.protocol !== "http:" && url.protocol !== "https:") return null;
  if (url.username !== "" || url.password !== "" || url.pathname !== "/" || url.search !== "" || url.hash !== "") return null;
  return url.origin;
}

/**
 * Whether a POST comes from this site (a login-CSRF guard: another site must not be able to put a browser into a
 * preview of its choosing). `Sec-Fetch-Site` must be `same-origin` when the browser sends it; otherwise a sent `Origin`
 * must name the request's own origin (scheme, host and port), or one of the configured `publicOrigins`. `X-Forwarded-Host`
 * is never trusted. Requests with neither (no browser) pass.
 */
export function isSameOriginPost(request: Request, options: Pick<PreviewOptions, "publicOrigins"> = {}): boolean {
  const site = request.headers.get("sec-fetch-site");
  if (site !== null) return site === "same-origin";
  const origin = request.headers.get("origin");
  if (origin === null) return true;
  let from: URL;
  try {
    from = new URL(origin);
  } catch {
    return false;
  }
  if (from.protocol !== "http:" && from.protocol !== "https:") return false;
  if (from.origin === new URL(request.url).origin) return true;
  return (options.publicOrigins ?? []).some((value) => sameOriginOf(value) === from.origin);
}

/**
 * Enters preview: checks the posted token, sets the cookie (expiring with the token) and redirects to the path. When
 * the link named the admin's origin (`admin`) and it is the origin the CMS says its admin is at, a second cookie keeps
 * that origin for the overlay; any other origin is dropped (the preview works, without the admin's focus link). With a
 * `slot` (the admin's pane), both go into that slot's cookies and the selector names it; the plain cookies (a client
 * that posts no slot; the bootstrap always names one) are left alone. Without one, the plain cookies are set and the selector is cleared.
 */
export async function enterPreview(request: Request, options: PreviewOptions): Promise<Response> {
  if (!isSameOriginPost(request, options)) return problemResponse(403, "Preview is entered from this site's own preview link only.");
  const entry = await readEntry(request);
  if (entry === null) return problemResponse(413, "The posted form is too large.");
  const { token, path, admin, slot, locale } = entry;
  if (!isPreviewToken(token)) return problemResponse(400, "Post a preview token (arp_…) as 'token'.");
  try {
    const session = await checkPreviewToken(token, options);
    const named = normalizeOrigin(admin);
    const trusted = named !== null && named === session.adminOrigin;
    const slotted = isPreviewSlot(slot) ? slot : null;
    const tokenName = slotted !== null ? slotCookieName(slotted) : PREVIEW_COOKIE;
    const adminName = slotted !== null ? slotAdminCookieName(slotted) : PREVIEW_ADMIN_COOKIE;
    // The locale the link names (a site with a host per locale) goes along as `aronia_locale`.
    const target = isPreviewLocale(locale) ? pathWithParam(safeRedirectPath(path), PREVIEW_LOCALE_PARAM, locale) : safeRedirectPath(path);
    // The pane's first load names its slot in the URL, as its later loads do.
    return redirect(slotted !== null ? pathWithParam(target, PREVIEW_SLOT_PARAM, slotted) : target, [
      cookie(tokenName, token, session.expiresAt, options),
      trusted ? cookie(adminName, named, session.expiresAt, options) : clearCookie(adminName, options),
      slotted !== null ? cookie(PREVIEW_SLOT_COOKIE, slotted, session.expiresAt, options, false) : clearCookie(PREVIEW_SLOT_COOKIE, options, false),
      ...(slotted !== null ? expiredSlots(request.headers.get("cookie"), slotted).flatMap((old) => [clearCookie(slotCookieName(old), options), clearCookie(slotAdminCookieName(old), options)]) : []),
    ]);
  } catch (error) {
    if (error instanceof AroniaError && error.code === "unauthenticated") {
      return problemResponse(401, `The preview link isn't valid: ${error.detail ?? error.message}`);
    }
    if (error instanceof AroniaError && error.reason === "timeout") return problemResponse(503, "The CMS didn't answer. Open the preview link again.");
    throw error;
  }
}

/**
 * How many slots' cookies a browser keeps on the site: entering one more expires the oldest. An admin tab uses three (the
 * pane's, and the compare route's or the changeset page's pictures' `a` and `b`), so sixteen is five tabs comparing at once.
 * A slot's two cookies are about 140 bytes of the `Cookie` header (a 13-character slot, a 36-character token, an admin
 * origin like `https://cms.example.com`), so sixteen are about 2.2 KB, and about 4 KB at the longest slots and a long
 * origin: well under the 8 KB that proxies commonly allow a request's headers, with room for the site's own cookies.
 */
export const MAX_PREVIEW_SLOTS = 16;

/** A same-origin path (else `/`) with a query parameter set (`aronia_slot`, `aronia_locale`). */
function pathWithParam(path: string, name: string, value: string): string {
  const url = new URL(isLocalPath(path) ? path : "/", "http://aronia.invalid");
  url.searchParams.set(name, value);
  return url.pathname + url.search + url.hash;
}

/**
 * The slots whose cookies go when `slot` is entered: beyond the newest `MAX_PREVIEW_SLOTS - 1` others, oldest first.
 * Browsers send cookies of one path oldest first (RFC 6265 5.4), so the header's order is their age.
 */
function expiredSlots(cookieHeader: string | null, slot: string): string[] {
  const prefix = slotCookieName("");
  const others: string[] = [];
  for (const part of (cookieHeader ?? "").split(";")) {
    const eq = part.indexOf("=");
    const name = eq > 0 ? part.slice(0, eq).trim() : "";
    if (!name.startsWith(prefix)) continue;
    const named = name.slice(prefix.length);
    if (isPreviewSlot(named) && named !== slot && !others.includes(named)) others.push(named);
  }
  return others.slice(0, Math.max(0, others.length - (MAX_PREVIEW_SLOTS - 1)));
}

/**
 * Leaves preview: clears the cookies and redirects to `?path` (same-origin) or `/`. With `?slot=` (the overlay's exit
 * link in the admin's pane), that slot's cookies and the selector; otherwise the plain cookies. Only the site's own pages
 * link here, so a browser that says it comes from another site (`Sec-Fetch-Site: cross-site`) is refused.
 */
export function exitPreview(request: Request, options: Pick<PreviewOptions, "secureCookie"> = {}): Response {
  if (request.headers.get("sec-fetch-site") === "cross-site") return problemResponse(403, "Preview is left from this site's own pages only.");
  const query = new URL(request.url).searchParams;
  const slot = query.get("slot");
  const cookies = isPreviewSlot(slot)
    ? [clearCookie(slotCookieName(slot), options), clearCookie(slotAdminCookieName(slot), options), clearCookie(PREVIEW_SLOT_COOKIE, options, false)]
    : [clearPreviewCookie(options), clearCookie(PREVIEW_ADMIN_COOKIE, options)];
  return redirect(safeRedirectPath(query.get("path")), cookies);
}

/** Proxies the CMS's preview event stream with the cookie's token (EventSource can't send it, and must not read it). */
export async function previewStream(request: Request, options: PreviewOptions): Promise<Response> {
  // The bridge names its slot in the URL, so a stream (and its reconnects) keeps reading its own frame's token.
  const params = new URL(request.url).searchParams;
  const slot = params.get("slot");
  const token = previewTokenFrom(request.headers.get("cookie"), isPreviewSlot(slot) ? slot : null);
  if (!token) return problemResponse(401, "Not in preview.");
  // Where the page is (the bridge's `since`), and where a dropped stream left off (the browser's own header).
  const since = params.get("since");
  const left = request.headers.get("last-event-id");
  let upstream: Response | null;
  // The limit is for the answer to start: the stream itself stays open.
  const late = new AbortController();
  const timer = setTimeout(() => late.abort(), options.timeoutMs ?? DEFAULT_TIMEOUT_MS);
  try {
    upstream = await (options.fetch ?? fetch)(`${options.baseUrl.replace(/\/+$/, "")}${QUERY_API_PATH}/preview/stream${since ? `?since=${encodeURIComponent(since)}` : ""}`, {
      headers: { Authorization: `Bearer ${token}`, Accept: "text/event-stream", ...(left ? { "Last-Event-ID": left } : {}) },
      signal: AbortSignal.any([request.signal, late.signal]),
    });
  } catch {
    // The CMS is away: the bridge asks again later, so this isn't an error of the site's to log each time.
    upstream = null;
  } finally {
    clearTimeout(timer);
  }
  // A 401 is final for the bridge, and a 400 is about its cursor, which it then leaves out; anything else it takes as passing.
  if (!upstream?.ok || !upstream.body) return problemResponse(upstream?.status === 401 || upstream?.status === 400 ? upstream.status : 502, "The preview stream isn't available.");
  return new Response(upstream.body, {
    headers: { "Content-Type": "text/event-stream; charset=utf-8", "Cache-Control": NO_STORE, "X-Accel-Buffering": "no" },
  });
}

function methodNotAllowed(allow: string): Response {
  return new Response(null, { status: 405, headers: { Allow: allow, "Cache-Control": NO_STORE } });
}

/**
 * Routes a request to preview's handlers when its path is under the base path; `null` otherwise, so an adapter can
 * call it first and fall through to the app.
 */
export async function handlePreviewRequest(request: Request, options: PreviewOptions): Promise<Response | null> {
  const base = options.basePath ?? PREVIEW_PATH;
  const { pathname } = new URL(request.url);
  if (pathname === base) {
    if (request.method === "POST") return enterPreview(request, options);
    if (request.method === "GET") return bootstrapPage(base, options.secureCookie ?? true);
    return methodNotAllowed("GET, POST");
  }
  if (pathname === `${base}/exit`) return request.method === "GET" ? exitPreview(request, options) : methodNotAllowed("GET");
  if (pathname === `${base}/stream`) return request.method === "GET" ? previewStream(request, options) : methodNotAllowed("GET");
  return null;
}

/**
 * The preview session of a request: the cookie's token, checked with the CMS. `null` outside preview or when the token
 * stopped working (the slot's: `options.slot`, the one the request named, else the selector cookie's; else the plain
 * cookie's). Its `adminOrigin` is the admin cookie's origin (the same slot's) while the CMS still names it, else null.
 * An adapter with the request at hand calls `previewSessionOfRequest`.
 */
export async function previewSessionOf(
  cookieHeader: string | null | undefined,
  options: Pick<PreviewOptions, "baseUrl" | "fetch" | "timeoutMs"> & { slot?: string | null; selector?: boolean },
): Promise<{ token: string; session: PreviewSession } | null> {
  const named = isPreviewSlot(options.slot) ? options.slot : null;
  const selector = options.selector ?? true;
  const slot = previewSlotFrom(cookieHeader, named, selector);
  const token = previewTokenFrom(cookieHeader, named, selector);
  if (!token) return null;
  try {
    const session = await checkPreviewToken(token, options);
    const origin = normalizeOrigin(cookieValue(cookieHeader, slot !== null ? slotAdminCookieName(slot) : PREVIEW_ADMIN_COOKIE));
    return { token, session: { ...session, adminOrigin: origin !== null && origin === session.adminOrigin ? origin : null } };
  } catch (error) {
    if (error instanceof AroniaError && error.code === "unauthenticated") return null;
    throw error;
  }
}

/**
 * The slot a request names itself (docs/spec/07-frontend.md#the-admin-preview-pane): the `aronia-preview-slot` header (a
 * frame's fetches), else the `aronia_slot` query parameter (its full-page loads), else that parameter on a same-origin
 * `Referer` (a server function called from a page loaded with it). Null when it names none.
 */
export function requestedPreviewSlot(request: { url: string; headers: { get(name: string): string | null } }): string | null {
  const header = request.headers.get(PREVIEW_SLOT_HEADER);
  if (isPreviewSlot(header)) return header;
  let url: URL;
  try {
    url = new URL(request.url);
  } catch {
    return null;
  }
  const param = url.searchParams.get(PREVIEW_SLOT_PARAM);
  if (isPreviewSlot(param)) return param;
  const referer = request.headers.get("referer");
  if (referer === null) return null;
  try {
    const from = new URL(referer);
    const named = from.searchParams.get(PREVIEW_SLOT_PARAM);
    return from.origin === url.origin && isPreviewSlot(named) ? named : null;
  } catch {
    return null;
  }
}

/**
 * The locale a preview request names (a site with a host per locale, in the admin's pane): the `aronia-preview-locale`
 * header (the frame's fetches), else the `aronia_locale` query parameter (its full-page loads), else that parameter on a
 * same-origin `Referer`. Null when it names none; only meaningful in preview (an adapter reads the host's locale first).
 */
export function requestedPreviewLocale(request: { url: string; headers: { get(name: string): string | null } }): string | null {
  const header = request.headers.get(PREVIEW_LOCALE_HEADER);
  if (isPreviewLocale(header)) return header;
  let url: URL;
  try {
    url = new URL(request.url);
  } catch {
    return null;
  }
  const param = url.searchParams.get(PREVIEW_LOCALE_PARAM);
  if (isPreviewLocale(param)) return param;
  const referer = request.headers.get("referer");
  if (referer === null) return null;
  try {
    const from = new URL(referer);
    const named = from.searchParams.get(PREVIEW_LOCALE_PARAM);
    return from.origin === url.origin && isPreviewLocale(named) ? named : null;
  } catch {
    return null;
  }
}

/** The parts of a site (`cms.site()`) the request helpers read. */
export type RequestSite = SiteOrigin & {
  readonly id?: string;
  readonly urlStrategy: string;
  readonly locales: readonly string[];
  readonly defaultLocale: string;
  readonly indexable?: boolean;
};

/**
 * The locale a request names on a site with a host per locale, or null when it names none: in preview the locale the
 * admin's pane named (`requestedPreviewLocale`; the pane frames one origin, which may be any locale's, so a locale it
 * names wins over the host's), else the locale whose origin the request's host is.
 */
function namedLocaleOf(site: RequestSite, request: { url: string; headers: { get(name: string): string | null } }, preview: boolean): string | null {
  const named = preview ? requestedPreviewLocale(request) : null;
  if (named !== null && site.locales.includes(named)) return named;
  return site.origins !== undefined ? localeFromHost(request.url, { origins: site.origins }) : null;
}

/**
 * The locale a request's address names before anything is resolved, or null when only `resolve` can say. On a site
 * with a host per locale it is the locale the request's host is an origin of (in preview the admin's pane's named
 * locale, else the default); elsewhere the path's prefix says it. A host that is no locale's origin (an alias or an
 * unknown host) names none outside preview.
 */
export function addressLocale(
  site: RequestSite,
  request: { url: string; headers: { get(name: string): string | null } },
  options: { path: string; preview: boolean },
): string | null {
  if (site.urlStrategy === "hostPerLocale") {
    const named = namedLocaleOf(site, request, options.preview);
    if (named !== null) return named;
    return options.preview ? site.defaultLocale : null;
  }
  return localeFromPath(options.path, site).locale;
}

/**
 * The locale a request reads on a site with a host per locale (`hostPerLocale`; undefined on other sites, whose paths
 * name it), for the framework adapters: in preview the locale the admin's pane named (`requestedPreviewLocale`; it
 * wins over the host's, since the pane frames one origin whatever the locale), else the locale whose origin the
 * request's host is, else the site's default locale. `resolveOfRequest` doesn't take the default on a host that is no
 * locale's origin outside preview: it resolves the full URL.
 */
export function localeOfRequest(site: RequestSite | null, request: { url: string; headers: { get(name: string): string | null } }, preview: boolean): string | undefined {
  if (site?.urlStrategy !== "hostPerLocale") return undefined;
  return namedLocaleOf(site, request, preview) ?? site.defaultLocale;
}

/** How `resolveOfRequest` resolves: by path in a locale (undefined: the path's own), or by the full URL. */
export interface RequestResolvers<R> {
  byPath(locale: string | undefined): Promise<R>;
  byUrl(url: string): Promise<R>;
}

/**
 * Resolves a request's page for the framework adapters, and says which locale it is in (for `redirectOfRequest`). On
 * any other site a request on a host that isn't the origin (outside preview, not a probe host) is resolved by its full
 * URL first, so an alias answers with its redirect to the origin; any other host gets the path's page as before. On
 * a site with a host per locale, where a path means nothing without its locale: the locale the request names
 * (`localeOfRequest` without its default) resolves the path. On a host that is no locale's origin, outside preview, the
 * full URL is resolved (`GET /resolve?url=`), which knows the aliases (an alias answers with a redirect to its origin)
 * and the host's site; a host it doesn't know is a 404 (`not_found`) on an indexable site, so a proxy that rewrites
 * `Host` shows up instead of serving one locale on every host, and on a site that isn't indexable (development,
 * staging, a local dev server) the default locale's page. An IP address or `localhost` (`isProbeHost`: a health check
 * of a pod or a load balancer) gets the default locale's page on an indexable site too. Such pages, for a host that is
 * no origin of the site, come back with `offOrigin`: the adapters render them `noindex` and keep them out of caches
 * (`no-store`), so they never take a cached page's place. In preview the pane frames one origin, so a request naming
 * no locale reads the default locale.
 */
export async function resolveOfRequest<R extends { kind: string; route?: { site?: string; locale: string }; locale?: string }>(
  site: RequestSite | null,
  request: { url: string; headers: { get(name: string): string | null } },
  options: { path: string; preview: boolean },
  resolvers: RequestResolvers<R>,
): Promise<{ result: R; locale: string | undefined; offOrigin: boolean }> {
  if (site?.urlStrategy !== "hostPerLocale") {
    const alias = options.preview ? null : await aliasRedirect(site, request, options.path, resolvers);
    return { result: alias ?? (await resolvers.byPath(undefined)), locale: undefined, offOrigin: false };
  }
  const named = namedLocaleOf(site, request, options.preview);
  if (named !== null) return { result: await resolvers.byPath(named), locale: named, offOrigin: false };
  if (!options.preview) {
    const requested = new URL(request.url);
    const url = urlOfPath(options.path, requested);
    try {
      const result = await resolvers.byUrl(url.href);
      // A host of another site is as unknown here as a host no site has.
      if (result.route?.site === undefined || site.id === undefined || result.route.site === site.id) {
        return { result, locale: result.route?.locale ?? result.locale, offOrigin: false };
      }
    } catch (error) {
      if (!isAroniaError(error, "not_found") || error.reason !== "host") throw error;
    }
    if (site.indexable !== false && !isProbeHost(requested.hostname)) {
      throw new AroniaError({
        type: "urn:aronia:problem:not_found",
        title: "Not found",
        status: 404,
        code: "not_found",
        reason: "host",
        detail: `${requested.host} is no origin of a locale of ${site.id ?? "the site"}: keep the original Host through the proxy, or redirect aliases before the front end.`,
        hint: null,
        fix: null,
        errors: [],
      });
    }
    return { result: await resolvers.byPath(site.defaultLocale), locale: site.defaultLocale, offOrigin: true };
  }
  return { result: await resolvers.byPath(site.defaultLocale), locale: site.defaultLocale, offOrigin: false };
}

/** What `siteOfRequest` reads of a client (an `AroniaClient`): its own site, the served sites and `resolve?url=`. */
export interface SiteSource {
  /** The site the client is bound to (`createClient`'s `site`, or the schema's only one), or null. */
  readonly siteId: string | null;
  /** The served sites the client may read (`GET /sites`, kept a minute by the client). */
  sites(): Promise<{ items: readonly (SiteOrigin & { readonly id: string; readonly indexable?: boolean })[] }>;
  /** What is published at a full URL, its site picked by the host's host names (aliases included). */
  resolveUrl(url: string): Promise<{ kind: string; location?: string; route?: { site?: string } }>;
}

/** The site a request is for (`siteOfRequest`), and whether the app serves several (a page then varies on `Host`). */
export interface RequestSiteChoice {
  site: string;
  /** True when the site was picked for this request (the preview token's, or the host name's) among several. */
  perRequest: boolean;
}

/** Hosts the CMS was asked about (`resolve?url=`): the site whose alias each is, or null for none, until when. */
const hostSites = new Map<string, { site: string | null; until: number }>();
const HOST_SITE_MS = 60_000;
const MAX_HOST_SITES = 256;

/** Whether a URL is on one of a site's origins (its port too, where the origin names one; the scheme doesn't matter). */
function onSite(url: URL, site: SiteOrigin): boolean {
  const origins = { ...(site.origins ?? {}), ...(site.origin !== null ? { "": site.origin } : {}) };
  return localeFromHost(url, { origins }) !== null;
}

/**
 * The site a request is for (docs/spec/07-frontend.md#which-site-and-locale), in `Aronia.Razor`'s order: the explicit
 * `site` (the adapter's option, else the client's own: `createClient`'s `site` or the schema's only site), else the
 * host's only served site, else the preview token's site (in preview), else the site whose origin (any locale's) the
 * request's host is, else the site the CMS says the host is an alias of (`resolve?url=`, kept a minute per host). A host
 * no site has is the first site's on a probe host (`localhost`, an IP address) or where the first site isn't indexable
 * (development, staging), and a 404 (`not_found`, reason `host`) otherwise, so a proxy that rewrites `Host` shows up.
 * Only the first two cost nothing per request; the served sites are kept a minute by the client.
 */
export async function siteOfRequest(
  client: SiteSource,
  request: { url: string },
  options: { site?: string | null; preview?: Pick<PreviewSession, "site"> | null } = {},
): Promise<RequestSiteChoice> {
  const explicit = options.site ?? client.siteId;
  if (explicit !== null && explicit !== undefined) return { site: explicit, perRequest: false };
  const sites = (await client.sites()).items;
  if (sites.length === 1) return { site: sites[0]!.id, perRequest: false };
  if (options.preview) return { site: options.preview.site, perRequest: true };
  const url = new URL(request.url);
  const matched = sites.find((site) => onSite(url, site));
  if (matched !== undefined) return { site: matched.id, perRequest: true };
  if (!isProbeHost(url.hostname)) {
    const aliased = await aliasSite(client, url, sites);
    if (aliased !== null) return { site: aliased, perRequest: true };
  }
  const first = sites[0];
  if (first !== undefined && (isProbeHost(url.hostname) || first.indexable === false)) return { site: first.id, perRequest: true };
  throw new AroniaError({
    type: "urn:aronia:problem:not_found",
    title: "Not found",
    status: 404,
    code: "not_found",
    reason: "host",
    detail: `${url.host} is no origin of a site: keep the original Host through the proxy, or name the site (the adapter's \`site\` option).`,
    hint: null,
    fix: null,
    errors: [],
  });
}

/** The site a host is an alias of, by what `resolve?url=` answers for its root (a redirect to a site's origin), or null. */
async function aliasSite(client: SiteSource, url: URL, sites: readonly (SiteOrigin & { readonly id: string })[]): Promise<string | null> {
  const host = url.host.toLowerCase();
  const now = Date.now();
  const kept = hostSites.get(host);
  if (kept !== undefined && kept.until > now) return kept.site;
  let site: string | null = null;
  try {
    const result = await client.resolveUrl(new URL("/", url).href);
    if (result.route?.site !== undefined) site = result.route.site;
    else if (result.kind === "redirect" && typeof result.location === "string" && /^https?:\/\//i.test(result.location)) {
      const target = new URL(result.location);
      site = sites.find((s) => onSite(target, s))?.id ?? null;
    }
  } catch (error) {
    if (!isAroniaError(error, "not_found")) throw error;
  }
  if (hostSites.size >= MAX_HOST_SITES) hostSites.clear();
  hostSites.set(host, { site, until: now + HOST_SITE_MS });
  return site;
}

/**
 * The full URL of a request's path as its adapter has it: the request's own, query included, when that is its path (a
 * router may have decoded some of it: TanStack's has `[` for `%5B` and `å` for `%C3%A5`), else the path on its origin.
 */
function urlOfPath(path: string, requested: URL): URL {
  const url = new URL(requested.origin + (path.startsWith("/") ? path : `/${path}`));
  return sameForm(url.pathname) === sameForm(requested.pathname) ? new URL(requested.href) : url;
}

/** A URL's path with one form for each character that means the same encoded or not, as `decodeURI` decides it. */
function sameForm(pathname: string): string {
  return pathname.replace(/%[0-9a-f]{2}/gi, (encoded) => {
    const character = String.fromCharCode(parseInt(encoded.slice(1), 16));
    return /[!-~]/.test(character) && !/["#$%&+,/:;<=>?@`{}\\]/.test(character) ? character : encoded.toUpperCase();
  });
}

/** Hosts that turned out to be no alias of a site (`host\nsite`), until when, so such a host costs a round trip a minute. */
const notAliases = new Map<string, number>();
const NOT_ALIAS_MS = 60_000;
const MAX_NOT_ALIASES = 256;

/**
 * On a site whose paths name the locale (or that has one), the redirect an alias answers with: for a request on a host
 * that isn't the site's origin (nor a probe host), the full URL is resolved (`GET /resolve?url=`), and a redirect to
 * the site's own origin (an alias's 308) is returned. Anything else (a host the CMS doesn't know, a proxy that rewrote
 * `Host`, another site's host) is null, and the path is served as on the origin: its canonical URL names the origin.
 */
async function aliasRedirect<R extends { kind: string }>(
  site: RequestSite | null,
  request: { url: string },
  path: string,
  resolvers: RequestResolvers<R>,
): Promise<R | null> {
  if (site === null || site.origin === null) return null;
  const requested = new URL(request.url);
  if (isProbeHost(requested.hostname) || localeFromHost(requested, { origins: { origin: site.origin } }) !== null) return null;
  const memo = `${requested.host.toLowerCase()}\n${site.id ?? ""}`;
  const now = Date.now();
  if ((notAliases.get(memo) ?? 0) > now) return null;
  const url = urlOfPath(path, requested);
  try {
    const result = await resolvers.byUrl(url.href);
    const location = (result as { location?: unknown }).location;
    if (result.kind === "redirect" && typeof location === "string" && sameOrigin(location, site.origin)) return result;
  } catch (error) {
    if (!isAroniaError(error, "not_found") || error.reason !== "host") throw error;
  }
  if (notAliases.size >= MAX_NOT_ALIASES) notAliases.clear();
  notAliases.set(memo, now + NOT_ALIAS_MS);
  return null;
}

function sameOrigin(location: string, origin: string): boolean {
  try {
    return new URL(location).origin === new URL(origin).origin;
  } catch {
    return false;
  }
}

/**
 * Where a redirect `resolve` returned sends the browser, for the framework adapters: a path in another locale of a site
 * with a host per locale goes to that locale's origin (`redirectLocation`), or in preview (the pane frames one origin)
 * stays on this one and names the locale (`aronia_locale`).
 */
export function redirectOfRequest(
  result: { location: string; locale?: string },
  site: SiteOrigin | null,
  locale: string | undefined,
  preview: boolean,
): string {
  if (preview && result.locale !== undefined && result.locale !== locale && result.location.startsWith("/")) {
    return pathWithParam(result.location, PREVIEW_LOCALE_PARAM, result.locale);
  }
  return redirectLocation(result, { site, ...(locale !== undefined ? { locale } : {}) });
}

/** `previewSessionOf` for a request: its cookies, and the slot it names (`requestedPreviewSlot`). */
export function previewSessionOfRequest(
  request: Request,
  options: Pick<PreviewOptions, "baseUrl" | "fetch" | "timeoutMs">,
): Promise<{ token: string; session: PreviewSession } | null> {
  return previewSessionOf(request.headers.get("cookie"), { ...options, slot: requestedPreviewSlot(request), selector: readsPreviewSelector(request) });
}

/** `previewTokenFrom` for a request (whether it is in preview, unchecked): its cookies, and the slot it names. */
export function previewTokenOfRequest(request: Request): string | null {
  return previewTokenFrom(request.headers.get("cookie"), requestedPreviewSlot(request), readsPreviewSelector(request));
}

/**
 * Whether a request may fall back to the selector cookie: a load into a frame (`Sec-Fetch-Dest: iframe`: a redirect's
 * target or a history entry in the admin's pane), or a browser that doesn't say. A frame's own fetches and links name
 * their slot, so anything else is the site opened in a tab of its own, which the admin's frames sharing its site (the
 * same host name, or the same registrable domain: ports and subdomains don't partition cookies) must not put in
 * preview. A tab of its own is in preview only through the slot it names (Open in a new tab gets one), with the badge and Exit.
 */
export function readsPreviewSelector(request: { headers: { get(name: string): string | null } }): boolean {
  const dest = request.headers.get("sec-fetch-dest");
  return dest === null || dest === "iframe" || dest === "frame";
}
