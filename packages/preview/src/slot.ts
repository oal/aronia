// Preview slots (docs/spec/07-frontend.md#the-admin-preview-pane): the names of the cookies a slot uses, shared by the
// server half (which sets them) and the browser half, and how a frame's requests name their slot. Every request a frame
// makes names it itself (M14-A2): fetches with the `aronia-preview-slot` header, full-page loads with the `aronia_slot`
// query parameter, the stream with `?slot=`. Cookies are per browser partition, so a cookie both frames write can't say
// which frame a request came from; the selector cookie is only the fallback for a load nothing could name (a redirect's
// target, a history entry a client-side router made). Kept apart from server.ts so the browser half doesn't pull in the
// server's imports.

/** The cookie that holds the preview token. */
export const PREVIEW_COOKIE = "aronia_preview";

/**
 * The cookie that holds the admin's origin when the preview link came from the admin's pane and the CMS confirmed that
 * origin (the overlay posts `aronia:focus` there, and takes `aronia:highlight` from there only).
 */
export const PREVIEW_ADMIN_COOKIE = "aronia_preview_admin";

/** The readable cookie the frame's script sets to name the slot its requests read. */
export const PREVIEW_SLOT_COOKIE = "aronia_preview_slot";

/** The request header a frame's fetches name their slot with. */
export const PREVIEW_SLOT_HEADER = "aronia-preview-slot";

/** The query parameter a frame's full-page loads name their slot with. */
export const PREVIEW_SLOT_PARAM = "aronia_slot";

/**
 * The request header a frame's fetches name the locale it previews with: a site with a host per locale serves every
 * locale on its own origin, and the pane frames one origin, so the locale travels beside the slot.
 */
export const PREVIEW_LOCALE_HEADER = "aronia-preview-locale";

/** The query parameter a frame's full-page loads name the locale it previews with. */
export const PREVIEW_LOCALE_PARAM = "aronia_locale";

/** Whether a value is a locale name as sites declare them (letters, digits and hyphens, at most 35). */
export function isPreviewLocale(value: unknown): value is string {
  return typeof value === "string" && /^[A-Za-z0-9-]{1,35}$/.test(value);
}

/** Where the frame's bootstrap leaves its slot and cookie flavour (sessionStorage, which is per tab). */
export const PREVIEW_SLOT_STORAGE = "aronia:preview";

/**
 * The prefix of the frame's `window.name` when the bootstrap left its slot state there too (M24): two frames of one site in
 * one tab share the site's sessionStorage, and `window.name` is the frame's own and kept across its navigations. A name
 * without the prefix is the site's (or the embedder's), and is left alone.
 */
export const PREVIEW_SLOT_WINDOW_NAME = "aronia:preview=";

/** The prefix of the sessionStorage key where a frame keeps what it last refreshed for, before its slot. */
const PREVIEW_REFRESHED_STORAGE = "aronia:preview-refreshed:";

/**
 * Where a frame's page is, for its stream: the cursor it was rendered at, or, when the frame already refreshed that page
 * and got it back as it was (from a cache, say), the later cursor it refreshed for. So it isn't reloaded for the same change
 * over and over. Null when the stream shouldn't say what the page missed: the frame can't remember (storage is blocked), or
 * it refreshed for this very cursor, which so many transactions were running at that the host left some out.
 */
export function refreshedCursor(win: Window, page: string): string | null {
  try {
    const key = PREVIEW_REFRESHED_STORAGE + (readSlotState(win)?.slot ?? "");
    const kept = win.sessionStorage.getItem(key) ?? "";
    // Written back, so storage that reads but doesn't write counts as blocked.
    win.sessionStorage.setItem(key, kept);
    const [from, to] = kept.split(" ");
    if (from !== page || !to) return page;
    return to === page ? null : to;
  } catch {
    return null;
  }
}

/** Keeps that the frame refreshes a page rendered at one cursor for what its stream had seen at another. */
export function keepRefreshedCursor(win: Window, page: string, seen: string): void {
  try {
    win.sessionStorage.setItem(PREVIEW_REFRESHED_STORAGE + (readSlotState(win)?.slot ?? ""), `${page} ${seen}`);
  } catch {
    // Storage is blocked: `refreshedCursor` says so too.
  }
}

/** The cookie that holds a slot's token. */
export function slotCookieName(slot: string): string {
  return `${PREVIEW_COOKIE}_s_${slot}`;
}

/** The cookie that holds a slot's admin origin. */
export function slotAdminCookieName(slot: string): string {
  return `${PREVIEW_ADMIN_COOKIE}_s_${slot}`;
}

/** Whether a value is a slot name: 8 to 32 letters and digits. */
export function isPreviewSlot(value: unknown): value is string {
  return typeof value === "string" && /^[A-Za-z0-9]{8,32}$/.test(value);
}

/** What the bootstrap left in the tab: the frame's slot (null outside the admin's pane) and whether cookies are Secure. */
export interface SlotState {
  slot: string | null;
  secure: boolean;
  /** The locale the pane previews (with a host per locale), or null. */
  locale?: string | null;
  /**
   * The frame was loaded static (`static=1` in the link's fragment, M24): a picture of the page, so the bridge opens no
   * stream and the overlay draws nothing and says nothing (and hides hints).
   */
  static?: boolean;
  /** The frame compares two pages (`compare=1` in the link's fragment): its overlay hides hints. */
  compare?: boolean;
}

function parseSlotState(raw: string): SlotState | null {
  try {
    const parsed = JSON.parse(raw) as { slot?: unknown; secure?: unknown; locale?: unknown; static?: unknown; compare?: unknown } | null;
    if (parsed === null || typeof parsed !== "object") return null;
    return {
      slot: isPreviewSlot(parsed.slot) ? parsed.slot : null,
      secure: parsed.secure !== false,
      locale: isPreviewLocale(parsed.locale) ? parsed.locale : null,
      ...(parsed.static === true ? { static: true } : {}),
      ...(parsed.compare === true ? { compare: true } : {}),
    };
  } catch {
    return null;
  }
}

/**
 * The frame's slot state, or null when the bootstrap left none (or storage is blocked): the frame's own from its
 * `window.name` first (two frames of one site in one tab share the tab's sessionStorage), else the tab's.
 */
export function readSlotState(win: Window): SlotState | null {
  try {
    const name = win.name;
    if (typeof name === "string" && name.startsWith(PREVIEW_SLOT_WINDOW_NAME)) {
      const own = parseSlotState(name.slice(PREVIEW_SLOT_WINDOW_NAME.length));
      if (own !== null) return own;
    }
  } catch {
    // A window whose name can't be read: the tab's storage, below.
  }
  try {
    const raw = win.sessionStorage.getItem(PREVIEW_SLOT_STORAGE);
    return raw === null ? null : parseSlotState(raw);
  } catch {
    return null;
  }
}

/**
 * Points the selector cookie at this tab's slot (or clears it, outside the admin's pane), so the request the frame makes
 * next reads its own token: called before the frame's own reloads and refreshes, and on every interaction in it. Returns
 * the slot, or null.
 */
export function claimPreviewSlot(doc: Document | undefined = typeof document === "undefined" ? undefined : document): string | null {
  const win = doc?.defaultView;
  if (!doc || !win) return null;
  const state = readSlotState(win);
  if (state === null) return null;
  const attributes = state.secure ? "; Path=/; Secure; SameSite=None; Partitioned" : "; Path=/; SameSite=Lax";
  try {
    doc.cookie = state.slot !== null ? `${PREVIEW_SLOT_COOKIE}=${state.slot}${attributes}` : `${PREVIEW_SLOT_COOKIE}=${attributes}; Max-Age=0`;
  } catch {
    // A document that can't set cookies (sandboxed without same-origin): the plain cookies are read.
  }
  return state.slot;
}

/** A URL with `aronia_slot` set to the slot, and `aronia_locale` to the locale when one is given (relative URLs resolve against `base`). */
export function withSlotParam(url: string | URL, slot: string, base?: string, locale: string | null = null): string {
  const parsed = new URL(url, base);
  parsed.searchParams.set(PREVIEW_SLOT_PARAM, slot);
  if (locale !== null) parsed.searchParams.set(PREVIEW_LOCALE_PARAM, locale);
  return parsed.toString();
}

/** A path and query without `aronia_slot` and `aronia_locale` (what the admin and the exit link see). */
export function withoutSlotParam(pathAndQuery: string): string {
  const at = pathAndQuery.indexOf("?");
  if (at < 0) return pathAndQuery;
  const query = new URLSearchParams(pathAndQuery.slice(at + 1));
  if (!query.has(PREVIEW_SLOT_PARAM) && !query.has(PREVIEW_LOCALE_PARAM)) return pathAndQuery;
  query.delete(PREVIEW_SLOT_PARAM);
  query.delete(PREVIEW_LOCALE_PARAM);
  const rest = query.toString();
  return pathAndQuery.slice(0, at) + (rest.length > 0 ? `?${rest}` : "");
}

/**
 * Reloads the page so the server renders it anew, naming the frame's slot in the URL (a reload of a URL without it would
 * read whatever the selector cookie names). Outside the admin's pane, a plain reload. The reload is remembered per window
 * so an edit starting while it is under way can stop it (`stopReload`) and have the refresh run after the edit.
 */
export function reloadPreview(doc: Document | undefined = typeof document === "undefined" ? undefined : document): void {
  reload(doc, true);
}

/**
 * Reloads the page without remembering it as a reload an edit may stop: the preview token expired and the page must go,
 * whatever is being typed.
 */
export function reloadPreviewUnrecorded(doc: Document | undefined = typeof document === "undefined" ? undefined : document): void {
  reload(doc, false);
}

function reload(doc: Document | undefined, recorded: boolean): void {
  const win = doc?.defaultView;
  if (!win) return;
  const state = readSlotState(win);
  const slot = state?.slot ?? null;
  const target = slot !== null ? withSlotParam(win.location.href, slot, undefined, state?.locale ?? null) : win.location.href;
  if (recorded) markReload(win);
  try {
    if (target === win.location.href) win.location.reload();
    else win.location.replace(target);
  } catch (error) {
    // The navigation never started: a later edit must not stop a reload that isn't there.
    if (recorded) reloading.delete(win);
    throw error;
  }
}

const reloading = new WeakMap<Window, object>();
const watching = new WeakSet<Window>();

/**
 * Notes that a reload under way on a window may be stopped by an edit starting meanwhile.
 *
 * `beforeunload` fires when the navigation starts, before the new document's response arrives (or while it is held),
 * and the old page stays interactive meanwhile: the note stays unless a handler cancels the navigation. Only then does
 * the page stay, with no reload left for a later edit to stop. Otherwise the note lives until an edit stops the reload
 * or the new document replaces the window.
 */
function markReload(win: Window): void {
  reloading.set(win, {});
  if (watching.has(win)) return;
  watching.add(win);
  win.addEventListener(
    "beforeunload",
    (event) => {
      watching.delete(win);
      const note = reloading.get(win);
      if (note === undefined) return;
      const clear = () => {
        if (reloading.get(win) === note) reloading.delete(win);
      };
      if (cancelled(event)) clear();
      // A handler registered after this one may still cancel it: decide once all have run.
      else
        queueMicrotask(() => {
          if (cancelled(event)) clear();
        });
    },
    { once: true },
  );
}

/** Whether a `beforeunload` event cancelled its navigation: a handler prevented it or asked the person to stay. */
function cancelled(event: Event): boolean {
  if (event.defaultPrevented) return true;
  // A plain `Event`'s `returnValue` is a boolean (`true` when not cancelled): only a `BeforeUnloadEvent`'s non-empty
  // string asks the person to stay.
  const returnValue = (event as BeforeUnloadEvent).returnValue;
  return typeof returnValue === "string" && returnValue.length > 0;
}

/**
 * Stops a preview reload that is under way, for an edit in place that starts meanwhile: the refresh runs again once the
 * edit ends. Returns whether one was under way. Only `reloadPreview`'s reloads count, never an expired token's.
 */
export function stopReload(doc: Document): boolean {
  const win = doc.defaultView;
  if (!win || !reloading.delete(win)) return false;
  win.stop();
  return true;
}

interface Transport {
  count: number;
  remove: () => void;
}

const transports = new WeakMap<Window, Transport>();

function sameOrigin(win: Window, url: string): URL | null {
  try {
    const parsed = new URL(url, win.location.href);
    return parsed.origin === win.location.origin ? parsed : null;
  } catch {
    return null;
  }
}

/**
 * Makes every request the frame makes name its slot (the admin's pane; nothing outside it): same-origin fetches get the
 * `aronia-preview-slot` header (a client-side router's loaders and server functions), and a same-origin link or form
 * nothing else handled (a full-page navigation) goes to its URL with `aronia_slot`. With a locale (a site with a host per
 * locale), `aronia-preview-locale` and `aronia_locale` name it the same way. Counted per window, so the overlay and the
 * bridge can both install it; returns a function that removes this installation.
 */
export function installSlotTransport(doc: Document | undefined = typeof document === "undefined" ? undefined : document): () => void {
  const win = doc?.defaultView;
  if (!doc || !win) return () => {};
  const state = readSlotState(win);
  const slot = state?.slot ?? null;
  if (slot === null) return () => {};
  const locale = state?.locale ?? null;
  const existing = transports.get(win);
  if (existing) {
    existing.count += 1;
    return once(win, existing);
  }
  const original = win.fetch;
  const RequestType = (win as Window & { Request?: typeof Request }).Request;
  const wrapped = function (this: unknown, input: RequestInfo | URL, init?: RequestInit): Promise<Response> {
    const request = RequestType !== undefined && input instanceof RequestType ? input : null;
    const url = request !== null ? request.url : input instanceof URL ? input.href : String(input);
    if (sameOrigin(win, url) !== null) {
      const headers = new Headers(init?.headers ?? request?.headers);
      if (!headers.has(PREVIEW_SLOT_HEADER)) headers.set(PREVIEW_SLOT_HEADER, slot);
      if (locale !== null && !headers.has(PREVIEW_LOCALE_HEADER)) headers.set(PREVIEW_LOCALE_HEADER, locale);
      return original.call(win, input, { ...init, headers });
    }
    return original.call(win, input, init);
  };
  if (typeof original === "function") win.fetch = wrapped as typeof fetch;
  const plain = (event: MouseEvent) => event.button === 0 && !event.metaKey && !event.ctrlKey && !event.shiftKey && !event.altKey;
  const onClick = (event: MouseEvent) => {
    // Bubbling to the window, after the page's own handlers: a client-side router's link has prevented the default.
    if (event.defaultPrevented || !plain(event)) return;
    const anchor = (event.target as Element | null)?.closest?.("a[href]") as HTMLAnchorElement | null;
    if (!anchor || anchor.hasAttribute("download")) return;
    const target = anchor.getAttribute("target");
    if (target !== null && target !== "" && target !== "_self") return;
    const url = sameOrigin(win, anchor.href);
    if (url === null || url.searchParams.get(PREVIEW_SLOT_PARAM) === slot) return;
    // A jump within the page stays one.
    if (url.hash.length > 0 && url.pathname === win.location.pathname && url.search === win.location.search) return;
    event.preventDefault();
    win.location.assign(withSlotParam(url, slot, undefined, locale));
  };
  const onSubmit = (event: SubmitEvent) => {
    if (event.defaultPrevented) return;
    const form = event.target as HTMLFormElement | null;
    if (!form || typeof form.getAttribute !== "function") return;
    const target = form.getAttribute("target");
    if (target !== null && target !== "" && target !== "_self") return;
    const action = sameOrigin(win, form.getAttribute("action") ?? win.location.href);
    if (action === null) return;
    if ((form.getAttribute("method") ?? "get").toLowerCase() === "get") {
      // A GET form replaces the action's query with its fields: the slot goes in as one.
      let input = form.querySelector(`input[name="${PREVIEW_SLOT_PARAM}"]`) as HTMLInputElement | null;
      if (input === null) {
        input = doc.createElement("input");
        input.type = "hidden";
        input.name = PREVIEW_SLOT_PARAM;
        form.appendChild(input);
      }
      input.value = slot;
      if (locale !== null) {
        let named = form.querySelector(`input[name="${PREVIEW_LOCALE_PARAM}"]`) as HTMLInputElement | null;
        if (named === null) {
          named = doc.createElement("input");
          named.type = "hidden";
          named.name = PREVIEW_LOCALE_PARAM;
          form.appendChild(named);
        }
        named.value = locale;
      }
    } else {
      form.setAttribute("action", withSlotParam(action, slot, undefined, locale));
    }
  };
  win.addEventListener("click", onClick);
  win.addEventListener("submit", onSubmit);
  const transport: Transport = {
    count: 1,
    remove: () => {
      if (win.fetch === (wrapped as typeof fetch)) win.fetch = original;
      win.removeEventListener("click", onClick);
      win.removeEventListener("submit", onSubmit);
    },
  };
  transports.set(win, transport);
  return once(win, transport);
}

function once(win: Window, transport: Transport): () => void {
  let done = false;
  return () => {
    if (done) return;
    done = true;
    transport.count -= 1;
    if (transport.count === 0) {
      transport.remove();
      transports.delete(win);
    }
  };
}
