// The browser half of preview (docs/spec/07-frontend.md#preview, #visual-editing): the SSE bridge that asks the
// framework to re-render when the stack's drafts change (server re-rendering, so no client-side data patching), the
// preview badge with the stack and expiry and an exit link, and the overlay that outlines editable regions. Inside the
// admin's preview pane (the origin the session names, which the link carried and the CMS confirmed), clicking one posts
// `aronia:focus` to the admin and `aronia:highlight` from the admin outlines a field's regions; standing alone,
// Alt-click copies the `aronia get` command for the field. Regions come from `data-aronia` attributes and, since M17-A,
// from stega marks in the page's text (docs/spec/07-frontend.md#stega), which the overlay finds without writing to the
// DOM the framework renders: their outlines are drawn in a layer of the overlay's own. Since M17-B the protocol is
// version 2: `aronia:ready` names the overlay's features, and `aronia:patch` from the admin writes a plain text field's
// value into the page as the editor types (docs/spec/07-frontend.md#editing-on-the-page; `patch.ts`). Since M17-C a
// double-click on a plain text field's region edits it in place (`edit.ts`): `aronia:fields` from the admin says which
// fields it takes from the page, and `aronia:edit` carries each change to the admin's editor session; refreshes wait
// while a region is being edited. Since M22-A `aronia:point` from the admin turns pointing on (or off): regions are
// outlined under the pointer, links included, and the next one clicked (or chosen with Enter) goes to the admin as
// `aronia:focus` without following a link or starting an edit; Escape ends it, telling the admin (`aronia:point`, off).
// Since M23 an admin that opens fields over the page says so in `aronia:fields` (`open`): a double-click, Enter or
// Alt-click on a region that isn't edited in place asks for its field (`aronia:focus` with `open` and the region's
// `rect`), and while the admin has one open (`aronia:opened`) the overlay says where its region is (`aronia:region`).
// Since M24 (`compare`, `compare.ts`) the admin outlines a changeset's changed regions (`aronia:outline`), the page says
// where it is as the person scrolls it (`aronia:scroll`), and the admin scrolls it to where the other frame is
// (`aronia:scrollTo`). A frame loaded static (`static=1` in the link's fragment, kept in its slot state) opens no stream
// and draws no overlay: a picture of the page. `aronia:browse` from the admin (the `browse` feature) turns the regions off
// while a person only looks around: the page answers a click as the site does, and nothing is outlined under the pointer.

import { placeAt, type CaretPlace } from "./caret.js";
import { getCommand, parseEditableRef } from "./editable.js";
import { MARKED_ATTRIBUTES, MarkIndex, cleanSelectedText, needsCleaning, type MarkRegion } from "./marks.js";
import { InPlaceEdit, findEditTarget, offers, readFields, type EditMessage, type EditTarget, type FieldsMessage } from "./edit.js";
import { PatchMemory, applyPatch, patchAddress, type PatchMessage } from "./patch.js";
import type { PreviewSession } from "./server.js";
import { claimPreviewSlot, installSlotTransport, keepRefreshedCursor, readSlotState, refreshedCursor, reloadPreview, withoutSlotParam } from "./slot.js";
import {
  GESTURE_MS,
  REFERENCE_LINE,
  REVEAL_LINE,
  SETTLE_MS,
  anchorsAt,
  fingerprint,
  lineTarget,
  readOutline,
  readScrollTo,
  type OutlineBlock,
  type OutlineMessage,
  type PlacedRegion,
  type ScrollAnchor,
  type ScrollMessage,
  type ScrollToMessage,
} from "./compare.js";

export interface BridgeOptions {
  /** The adapter's proxied stream. Default `/__aronia/preview/stream`. */
  streamUrl?: string;
  /**
   * Which events there were when the page was rendered (the session's `cursor`). When there have been others by the time the
   * stream starts, the page refreshes once. Without it (an older CMS) the page counts as current when the stream starts.
   */
  cursor?: string | undefined;
  /** Asks the framework to re-render with the new drafts (`router.invalidate()`, `router.refresh()`, a reload). */
  refresh: () => void | Promise<void>;
  /** Called when the token stopped working: the stream says it expired, or a stream that ended is answered with 401. Default: reload (naming the frame's slot), which shows published content. */
  onExpired?: () => void;
  /** Changes closer together than this are one refresh. Default 150 ms. */
  debounceMs?: number;
  /** An EventSource implementation (for tests). */
  EventSource?: typeof EventSource;
  /** The document whose slot the bridge reads (for tests). Default `document`. */
  document?: Document;
}

/**
 * Starts the bridge. Returns a function that stops it. In the admin's pane the stream names the frame's slot, and so
 * does every request a refresh makes (fetches with the slot header, a reload with the slot parameter: see
 * `installSlotTransport`), so the frame keeps reading its own layer when another tab previews another one
 * (docs/spec/07-frontend.md#the-admin-preview-pane).
 *
 * The stream sends only what happens after it opened, so it is told where the page is: the page's `cursor`, then the last
 * event a stream sent. Its `ready` says whether a change was missed (docs/spec/07-frontend.md#a-change-the-stream-missed).
 *
 * The browser opens a dropped stream again by itself, but gives up for good on any answer that isn't a stream (the 502 of
 * a front end whose CMS is restarting). The bridge then asks why, and opens a new one later unless the answer is final
 * (docs/spec/07-frontend.md#a-stream-that-ended).
 */
export function startPreviewBridge(options: BridgeOptions): () => void {
  const Source = options.EventSource ?? globalThis.EventSource;
  if (!Source) return () => {};
  const doc = options.document ?? (typeof document === "undefined" ? undefined : document);
  const hold = doc ? holdOf(doc) : null;
  const slot = claimPreviewSlot(doc);
  const uninstall = installSlotTransport(doc);
  // A static frame (a picture of the page, M24) holds no stream open: a browser allows a host six connections over HTTP/1.1.
  if (isStatic(doc)) return uninstall;
  const base = options.streamUrl ?? "/__aronia/preview/stream";
  const win = doc?.defaultView;
  const page = options.cursor;
  // Where the page is: what it was rendered at, then the last cursor a stream sent (each event's id), which the page shows
  // or has a refresh on its way for. A stream the bridge opens itself is new to the browser, so only its address says this.
  let at = (page && win ? refreshedCursor(win, page) : page) ?? undefined;
  // The cursor of the last change the page was behind, kept when it refreshes for it.
  let changed: string | undefined;
  let source: EventSource;
  let timer: ReturnType<typeof setTimeout> | undefined;
  const debounce = options.debounceMs ?? 150;
  // When the last refresh for a change started, and when the stream ended (until the next `ready`).
  let refreshedAt = -Infinity;
  let endedAt: number | undefined;
  // A refresh that was due while the stream was away: the CMS may be too, and the page would become an error page.
  let waiting = false;
  // Whether the refresh on its way is only to make up for one that may have failed.
  let again = false;
  const later = (ms: number) => {
    clearTimeout(timer);
    timer = setTimeout(() => {
      // A region is being edited in place: the refresh waits until the edit ends (then runs once).
      if (hold && hold.count > 0) hold.pending = true;
      else if (endedAt !== undefined) waiting = true;
      else {
        // Kept as the refresh starts: what it asks for now is at least this new.
        if (win && page && changed) keepRefreshedCursor(win, page, changed);
        refreshedAt = again ? -Infinity : Date.now();
        again = false;
        void options.refresh();
      }
    }, ms);
  };
  const behind = () => {
    changed = at;
    again = false;
    later(debounce);
  };
  // Whether a stream ever started on this page, and what a failed one waits before the next.
  let started = false;
  let delay = RETRY_MS;
  let retry: ReturnType<typeof setTimeout> | undefined;
  // The host couldn't read the cursor it was given, so it can't say what the page missed.
  let unread = false;
  const stopped = new AbortController();
  const ready = (event: Event) => {
    started = true;
    delay = RETRY_MS;
    at = idOf(event) ?? at;
    // The CMS may have gone while a refresh was asking it for a change the stream had already sent.
    const doubtful = endedAt !== undefined && refreshedAt >= endedAt - DOUBT_MS;
    endedAt = undefined;
    if (missedChange(event) || unread) behind();
    else if (waiting) later(debounce);
    else if (doubtful) {
      again = true;
      later(debounce);
    }
    unread = waiting = false;
  };
  const expired = () => {
    source.close();
    (options.onExpired ?? (() => reloadPreview(doc)))();
  };
  const connect = () => {
    const query = [...(slot !== null ? [`slot=${slot}`] : []), ...(at ? [`since=${encodeURIComponent(at)}`] : [])].join("&");
    const url = query ? `${base}${base.includes("?") ? "&" : "?"}${query}` : base;
    source = new Source(url, { withCredentials: true });
    source.addEventListener("ready", ready);
    source.addEventListener("change", (event) => {
      at = idOf(event) ?? at;
      behind();
    });
    source.addEventListener("expired", expired);
    source.addEventListener("error", () => void failed(url));
  };
  const failed = async (url: string) => {
    endedAt ??= Date.now();
    // Otherwise the connection dropped, and the browser is opening it again.
    if (source.readyState !== CLOSED) return;
    const status = await streamStatus(url, stopped.signal);
    if (stopped.signal.aborted) return;
    // The token stopped working while the stream was away. On a page whose stream never started a reload could go on
    // forever, so there nothing happens.
    if (status === 401) return started ? expired() : undefined;
    if (status === 400 && at) {
      // Not a cursor this host reads (its database was moved, say): the next stream starts without one.
      at = undefined;
      unread = true;
    }
    // Nothing here is a stream: a site without the preview routes. One that did stream is behind a proxy that has lost it for now.
    else if (!started && status >= 200 && status < 500 && status !== 408 && status !== 429) return;
    retry = setTimeout(connect, delay);
    delay = Math.min(delay * 2, MAX_RETRY_MS);
  };
  connect();
  // After an edit in place the held refresh runs, a moment later, so the commit's own write (its change event resets
  // the timer) is one refresh with it.
  const released = () => later(Math.max(debounce, RELEASE_MS));
  hold?.listeners.add(released);
  return () => {
    clearTimeout(timer);
    clearTimeout(retry);
    stopped.abort();
    hold?.listeners.delete(released);
    source.close();
    uninstall();
  };
}

/** `EventSource.CLOSED`: the browser won't open the stream again. */
const CLOSED = 2;

/** How long the bridge waits before it opens a stream the browser gave up on: this, then twice as long each time, up to the most. */
const RETRY_MS = 2000;
const MAX_RETRY_MS = 30_000;

/** A refresh that started this shortly before its stream ended may have asked a CMS that was gone. */
const DOUBT_MS = 10_000;

/**
 * What the stream's address answers, which an EventSource doesn't say: the status, 0 when nothing answers, or 503 for a
 * stream (it is there again; the caller opens it after its wait, when this one's place is free).
 */
async function streamStatus(url: string, signal: AbortSignal): Promise<number> {
  const asked = new AbortController();
  const abort = () => asked.abort();
  signal.addEventListener("abort", abort);
  try {
    const response = await fetch(url, { headers: { Accept: "text/event-stream" }, credentials: "include", cache: "no-store", signal: asked.signal });
    return response.ok && response.headers.get("content-type")?.startsWith("text/event-stream") ? 503 : response.status;
  } catch {
    return 0;
  } finally {
    signal.removeEventListener("abort", abort);
    abort();
  }
}

function idOf(event: Event | undefined): string | undefined {
  return (event as MessageEvent | undefined)?.lastEventId || undefined;
}

/** Whether a `ready` says that the stack changed since where the page, or the dropped stream, was (`{"position":42,"changed":true}`). */
function missedChange(event: Event | undefined): boolean {
  try {
    return (JSON.parse((event as MessageEvent<string>).data) as { changed?: unknown }).changed === true;
  } catch {
    return false;
  }
}

/** Whether the frame was loaded static (`static=1` in the preview link's fragment): no stream, no overlay (M24). */
function isStatic(doc: Document | undefined): boolean {
  const win = doc?.defaultView;
  return win != null && readSlotState(win)?.static === true;
}

/** How long after an edit in place ends the refresh it held back runs (unless a change event comes first). */
const RELEASE_MS = 400;

/** Refreshes held back while a region of the document is being edited in place (shared by the bridge and the overlay). */
interface RefreshHold {
  count: number;
  pending: boolean;
  listeners: Set<() => void>;
}

const holds = new WeakMap<Document, RefreshHold>();

function holdOf(doc: Document): RefreshHold {
  let hold = holds.get(doc);
  if (!hold) {
    hold = { count: 0, pending: false, listeners: new Set() };
    holds.set(doc, hold);
  }
  return hold;
}

/**
 * Holds back the bridge's refreshes for a document (a region of it is being edited in place) until the returned
 * function is called; a refresh asked for meanwhile runs once then.
 */
export function holdRefreshes(doc: Document): () => void {
  const hold = holdOf(doc);
  hold.count++;
  let done = false;
  return () => {
    if (done) return;
    done = true;
    hold.count--;
    if (hold.count === 0 && hold.pending) {
      hold.pending = false;
      for (const listener of hold.listeners) listener();
    }
  };
}

export interface OverlayOptions {
  session: PreviewSession;
  /** The exit route. Default `/__aronia/preview/exit`. */
  exitUrl?: string;
  /**
   * The admin's origin, for `postMessage` when the page runs in its preview pane. Default: the session's (the origin
   * the preview link named and the CMS confirmed). Never the referrer: any page can frame a site that allows it.
   */
  adminOrigin?: string | null;
  document?: Document;
}

/**
 * The preview protocol's version, on every message between the overlay and the admin (docs/spec/07-frontend.md#visual-editing):
 * 2 since M17 (docs/spec/07-frontend.md#editing-on-the-page). A message with another version is ignored.
 */
export const PREVIEW_PROTOCOL_VERSION = 2;

/** How far a pointer moves between press and release, in the page's pixels, before it is a drag. */
const DRAGGED = 8;
/** What a press and a release send before a click: swallowed while pointing (M22-A). */
const PRESSES = ["pointerdown", "mousedown", "pointerup", "mouseup"] as const;

/**
 * What this overlay does beyond focus and highlight, said in `aronia:ready`: reads stega marks, applies `aronia:patch`,
 * edits plain text in place (`aronia:fields`, `aronia:edit`), points (`aronia:point`, M22-A), asks for fields to be
 * opened over the page (`open` in `aronia:fields`, `aronia:opened`, `aronia:region`, M23), compares two frames
 * (`aronia:outline`, `aronia:scroll`, `aronia:scrollTo`, M24), and leaves the page to itself (`aronia:browse`).
 */
export const PREVIEW_FEATURES: readonly string[] = ["stega", "patch", "edit", "point", "open", "compare", "blocks", "browse"];

/**
 * What a static frame (a picture of the page, M24) says in its one `aronia:ready`: that it is static, and that it keeps its
 * slot state apart from the tab's other frames (`compare`), so the admin may load more pictures of the site at once.
 */
export const STATIC_FEATURES: readonly string[] = ["compare", "static"];

/** The person's own gestures in a frame, after which its scrolling is theirs for a moment (M24). */
const GESTURES = ["wheel", "touchstart", "touchmove", "keydown", "pointerdown"] as const;

/** How long the admin waits for a second click before it opens a field the page can edit. */
const TYPED_AT_ONCE_MS = 500;

/** Where a region is, in the pixels of the page's own viewport. */
export interface RegionRect {
  x: number;
  y: number;
  width: number;
  height: number;
}

/** Preview to admin: a region was clicked; the admin focuses the field. */
export interface FocusMessage {
  type: "aronia:focus";
  version: number;
  entry: string;
  locale: string;
  path: string;
  /** With `open` in `aronia:fields` (M23): where the region is. */
  rect?: RegionRect | null;
  /** With `open` in `aronia:fields` (M23): the person asked for the field (a double-click, Enter, Alt-click). */
  open?: true;
  /** Where in the region's text the person clicked, for the caret in the field. */
  caret?: CaretPlace;
}

/** Admin to preview (M23): the region whose field is open over the page (its place is sent as it moves), or null for none. */
export interface OpenedMessage {
  type: "aronia:opened";
  version: number;
  ref: { entry: string; locale: string; path: string } | null;
}

/**
 * Preview to admin (M23): where the region of the open field is now (`rect`, null while the page doesn't show it), or,
 * with `ended`, that the person clicked the page outside every region (`away`) or pressed Escape there (`escape`).
 */
export interface RegionMessage {
  type: "aronia:region";
  version: number;
  entry: string;
  locale: string;
  path: string;
  rect: RegionRect | null;
  ended?: "away" | "escape";
}

/** Preview to admin: the overlay is listening (after each load), on this page, and does these things (`features`). */
export interface ReadyMessage {
  type: "aronia:ready";
  version: number;
  path: string;
  features: string[];
}

export type { PatchMessage } from "./patch.js";
export type { OutlineEntry, OutlineMessage, OutlineStyle, ScrollAnchor, ScrollMessage, ScrollToMessage } from "./compare.js";
export type { EditMessage, EditMessages, EditableField, FieldsMessage, OpenMode } from "./edit.js";

/**
 * Admin to preview: outline the regions of a field (`path`), or of the whole entry (no `path`); `entry: null` clears
 * the outline.
 */
export interface HighlightMessage {
  type: "aronia:highlight";
  version: number;
  entry: string | null;
  path?: string;
}

/** Whether a region's path is the field's or inside it (`sections[k:a].headline` is inside `sections` and `sections[k:a]`). */
export function pathWithin(regionPath: string, fieldPath: string): boolean {
  return regionPath === fieldPath || regionPath.startsWith(`${fieldPath}.`) || regionPath.startsWith(`${fieldPath}[`);
}

/** Reads a highlight message: null for anything else, or another major version of the protocol. */
export function readHighlight(data: unknown): HighlightMessage | null {
  if (typeof data !== "object" || data === null) return null;
  const m = data as { type?: unknown; version?: unknown; entry?: unknown; path?: unknown };
  if (m.type !== "aronia:highlight" || m.version !== PREVIEW_PROTOCOL_VERSION) return null;
  if (m.entry !== null && typeof m.entry !== "string") return null;
  if (m.path !== undefined && typeof m.path !== "string") return null;
  return { type: "aronia:highlight", version: PREVIEW_PROTOCOL_VERSION, entry: m.entry, ...(typeof m.path === "string" ? { path: m.path } : {}) };
}

/**
 * Admin to preview (M22-A): outline regions under the pointer and send the next one clicked (or chosen with Enter) as
 * `aronia:focus`, without following a link or starting an edit (`on: true`), or stop (`on: false`). Preview to admin
 * with `on: false` when Escape ended it there.
 */
export interface PointMessage {
  type: "aronia:point";
  version: number;
  on: boolean;
}

/** Reads a point message: null for anything else, or another version of the protocol. */
export function readPoint(data: unknown): PointMessage | null {
  if (typeof data !== "object" || data === null) return null;
  const m = data as { type?: unknown; version?: unknown; on?: unknown };
  if (m.type !== "aronia:point" || m.version !== PREVIEW_PROTOCOL_VERSION || typeof m.on !== "boolean") return null;
  return { type: "aronia:point", version: PREVIEW_PROTOCOL_VERSION, on: m.on };
}

/**
 * Admin to preview: the person browses (`on: true`), so no region is outlined under the pointer and a click on one is the
 * page's; or the regions answer again (`on: false`, as they do until the admin says otherwise). What the admin highlights
 * is outlined either way, and pointing works in both.
 */
export interface BrowseMessage {
  type: "aronia:browse";
  version: number;
  on: boolean;
}

/** Reads a browse message: null for anything else, or another version of the protocol. */
export function readBrowse(data: unknown): BrowseMessage | null {
  if (typeof data !== "object" || data === null) return null;
  const m = data as { type?: unknown; version?: unknown; on?: unknown };
  if (m.type !== "aronia:browse" || m.version !== PREVIEW_PROTOCOL_VERSION || typeof m.on !== "boolean") return null;
  return { type: "aronia:browse", version: PREVIEW_PROTOCOL_VERSION, on: m.on };
}

/** Reads an opened message: null for anything else, or another version of the protocol. */
export function readOpened(data: unknown): OpenedMessage | null {
  if (typeof data !== "object" || data === null) return null;
  const m = data as { type?: unknown; version?: unknown; ref?: unknown };
  if (m.type !== "aronia:opened" || m.version !== PREVIEW_PROTOCOL_VERSION) return null;
  if (m.ref === null) return { type: "aronia:opened", version: PREVIEW_PROTOCOL_VERSION, ref: null };
  if (typeof m.ref !== "object") return null;
  const { entry, locale, path } = m.ref as { entry?: unknown; locale?: unknown; path?: unknown };
  if (typeof entry !== "string" || typeof locale !== "string" || typeof path !== "string" || entry.length === 0 || path.length === 0) return null;
  return { type: "aronia:opened", version: PREVIEW_PROTOCOL_VERSION, ref: { entry, locale, path } };
}

/** Reads a patch message: null for anything else, or another version of the protocol. */
export function readPatch(data: unknown): PatchMessage | null {
  if (typeof data !== "object" || data === null) return null;
  const m = data as Partial<Record<keyof PatchMessage, unknown>>;
  if (m.type !== "aronia:patch" || m.version !== PREVIEW_PROTOCOL_VERSION) return null;
  const { entry, locale, path, value, previous } = m;
  if (typeof entry !== "string" || (locale !== null && typeof locale !== "string") || typeof path !== "string" || typeof value !== "string" || typeof previous !== "string") return null;
  if (entry.length === 0 || path.length === 0) return null;
  return { type: "aronia:patch", version: PREVIEW_PROTOCOL_VERSION, entry, locale, path, value, previous };
}

// In a cascade layer, so any rule of the site's wins; the regions' look comes from custom properties a site sets
// (`--aronia-region-color`, `-width`, `-style`, `-offset`, `-fade-in`, `-fade-out`, `-delay`, `-group-strength`,
// `--aronia-highlight-fill`). Hover outlines the innermost region under the pointer only, not every region around it,
// after a short delay (passing over doesn't flash) and fading in and out; a region holding others (a list, an item) is
// outlined fainter, unless it is the one highlighted (as specific as the resting rule's transparent outline, or it wins). Transitions start a moment after mounting, so the outlines don't fade out on load. The badge's link
// is the exception (`!important`): most sites colour every `a`, for their own background, not the badge's.
const HIDE_HINTS_STYLE = ".aronia-hint{display:none!important}";

const OVERLAY_STYLE = `@layer aronia{
html[data-aronia-overlay]:not([data-aronia-browse]) [data-aronia]{cursor:pointer}
html[data-aronia-overlay] [data-aronia]{outline:var(--aronia-region-width,2px) var(--aronia-region-style,solid) transparent;outline-offset:var(--aronia-region-offset,4px)}
html[data-aronia-overlay][data-aronia-settled] [data-aronia]{transition:outline-color var(--aronia-region-fade-out,.25s) ease-out}
html[data-aronia-overlay]:not([data-aronia-browse]) [data-aronia]:is(:hover:not(:has([data-aronia]:hover)),:focus-visible){outline-color:var(--aronia-region-color,#2563eb);transition-duration:var(--aronia-region-fade-in,.12s);transition-delay:var(--aronia-region-delay,80ms)}
html[data-aronia-overlay]:not([data-aronia-browse]) [data-aronia]:not(.aronia-highlight):has([data-aronia]):hover:not(:has([data-aronia]:hover)){outline-color:color-mix(in srgb,var(--aronia-region-color,#2563eb) var(--aronia-region-group-strength,40%),transparent)}
html[data-aronia-overlay][data-aronia-link-hover] [data-aronia]:not(.aronia-highlight):hover:not(:has([data-aronia]:hover)){outline-color:transparent}
html[data-aronia-overlay][data-aronia-taps] [data-aronia]:not(.aronia-highlight):not(:focus-visible):hover:not(:has([data-aronia]:hover)){outline-color:transparent}
@media (prefers-reduced-motion:reduce){html[data-aronia-overlay] [data-aronia]{transition:none!important}}
html[data-aronia-overlay] [data-aronia].aronia-highlight{outline:calc(var(--aronia-region-width,2px) + 1px) solid var(--aronia-region-color,#2563eb);outline-offset:var(--aronia-region-offset,4px);background-color:var(--aronia-highlight-fill,color-mix(in srgb,var(--aronia-region-color,#2563eb) 10%,transparent))}
#aronia-regions{position:absolute;top:0;left:0;width:0;height:0;overflow:visible;z-index:2147483646;pointer-events:none}
#aronia-regions>div{position:absolute;box-sizing:border-box;pointer-events:none;border-radius:1px;outline:var(--aronia-region-width,2px) var(--aronia-region-style,solid) var(--aronia-region-color,#2563eb);outline-offset:var(--aronia-region-offset,4px)}
#aronia-regions>.aronia-mark-hover{opacity:0}
html[data-aronia-settled] #aronia-regions>.aronia-mark-hover{transition:opacity var(--aronia-region-fade-out,.25s) ease-out}
#aronia-regions>.aronia-mark-hover[data-on]{opacity:1;transition-duration:var(--aronia-region-fade-in,.12s);transition-delay:var(--aronia-region-delay,80ms)}
html[data-aronia-taps] #aronia-regions>.aronia-mark-hover{opacity:0}
#aronia-regions>.aronia-mark-highlight{outline-width:calc(var(--aronia-region-width,2px) + 1px);background-color:var(--aronia-highlight-fill,color-mix(in srgb,var(--aronia-region-color,#2563eb) 10%,transparent))}
html[data-aronia-overlay][data-aronia-mark-hover],html[data-aronia-overlay][data-aronia-mark-hover] *{cursor:pointer}
html[data-aronia-overlay][data-aronia-pointing],html[data-aronia-overlay][data-aronia-pointing] *{cursor:crosshair!important}
html[data-aronia-overlay] [data-aronia-editing],html[data-aronia-overlay] [data-aronia-editing] *{cursor:text}
[data-aronia-editing]{outline:calc(var(--aronia-region-width,2px) + 1px) solid var(--aronia-region-color,#2563eb)!important;outline-offset:var(--aronia-region-offset,4px);background-color:var(--aronia-highlight-fill,color-mix(in srgb,var(--aronia-region-color,#2563eb) 10%,transparent))}
#aronia-regions>.aronia-link-hint{outline:none;border-radius:4px;padding:.2em .5em;background:#111;color:#fff;font:12px/1.3 system-ui,sans-serif;white-space:nowrap;box-shadow:0 1px 4px rgba(0,0,0,.3);opacity:0}
#aronia-regions>.aronia-link-hint[data-on]{opacity:1;transition:opacity var(--aronia-region-fade-in,.12s) var(--aronia-region-delay,80ms)}
#aronia-regions>.aronia-compare-outline{outline:2px solid var(--aronia-compare-after-color,#0f766e);outline-offset:3px;border-radius:2px}
#aronia-regions>.aronia-compare-outline[data-style=dashed]{outline-style:dashed;outline-color:var(--aronia-compare-before-color,#b45309)}
#aronia-regions>.aronia-compare-outline[data-block]{outline-width:1.5px;opacity:.55}
#aronia-regions>.aronia-compare-outline[data-current]{outline-width:3px;opacity:1;background-color:color-mix(in srgb,var(--aronia-compare-after-color,#0f766e) 12%,transparent)}
#aronia-regions>.aronia-compare-outline[data-style=dashed][data-current]{background-color:color-mix(in srgb,var(--aronia-compare-before-color,#b45309) 12%,transparent)}
#aronia-regions>.aronia-compare-outline[data-fallback][data-current]{background-color:transparent}
#aronia-regions>.aronia-compare-label{outline:none;padding:.1em .45em;border-radius:3px;background:var(--aronia-compare-after-color,#0f766e);color:#fff;font:600 11px/1.4 system-ui,sans-serif;white-space:nowrap}
#aronia-regions>.aronia-compare-label[data-style=dashed]{background:var(--aronia-compare-before-color,#b45309)}
.aronia-hint{display:inline-block;max-width:100%}
.aronia-hint:not([data-aronia-editing]){color:var(--aronia-hint-color,currentColor);font-style:italic;text-decoration:underline dashed;text-decoration-thickness:1px;text-underline-offset:.18em;-webkit-user-select:none;user-select:none}
.aronia-hint[data-kind=asset],.aronia-hint[data-kind=components]{display:flex;align-items:center;justify-content:center;min-height:var(--aronia-hint-height,8rem);padding:.5em;border:1px dashed var(--aronia-hint-border,currentColor);border-radius:var(--aronia-hint-radius,6px);text-align:center;text-decoration:none}
html[data-aronia-compare] .aronia-hint{display:none!important}
#aronia-live{position:absolute;width:1px;height:1px;margin:-1px;padding:0;overflow:hidden;clip:rect(0 0 0 0);white-space:nowrap;border:0}
@media (prefers-reduced-motion:reduce){#aronia-regions>div{transition:none!important}}
#aronia-preview-badge{position:fixed;z-index:2147483647;right:12px;bottom:12px;display:flex;gap:.6em;align-items:center;
padding:.45em .8em;border-radius:999px;background:#111;color:#fff;font:13px/1.3 system-ui,sans-serif;box-shadow:0 2px 8px rgba(0,0,0,.3)}
#aronia-preview-badge a{color:#8ab4f8!important}
}`;

/** The smallest rectangle around some; null for none. */
function unite(rects: readonly RegionRect[]): RegionRect | null {
  if (rects.length === 0) return null;
  const x = Math.min(...rects.map((r) => r.x));
  const y = Math.min(...rects.map((r) => r.y));
  return { x, y, width: Math.max(...rects.map((r) => r.x + r.width)) - x, height: Math.max(...rects.map((r) => r.y + r.height)) - y };
}

/** Describes the stack for the badge: "shared drafts + 2 changesets". */
export function describeStack(session: Pick<PreviewSession, "shared" | "changesets">): string {
  const parts: string[] = [];
  if (session.shared) parts.push("shared drafts");
  if (session.changesets.length > 0) parts.push(`${session.changesets.length} changeset${session.changesets.length === 1 ? "" : "s"}`);
  return parts.length > 0 ? parts.join(" + ") : "published content";
}

/** Mounts the badge and the editing overlay. Returns a function that removes them. */
export function mountPreviewOverlay(options: OverlayOptions): () => void {
  const doc = options.document ?? document;
  const win = doc.defaultView ?? window;
  const root = doc.documentElement;
  // The frame's slot (the admin's pane): every request the page makes names it (the transport), so it reads its own
  // layer; the selector cookie, pointed at it on load and on every interaction, covers a load nothing could name.
  const slot = claimPreviewSlot(doc);
  const uninstall = installSlotTransport(doc);
  // A static frame (a picture of the page, M24): its requests still name its slot, nothing is drawn, and it says only that
  // it is there (once, to an admin origin the host confirms), so the admin knows the site keeps its frames apart. Its
  // sheet hides the hints the page may have been rendered with (hints aren't in a picture).
  if (isStatic(doc)) {
    const hide = doc.createElement("style");
    hide.textContent = HIDE_HINTS_STYLE;
    doc.head.appendChild(hide);
    const at = options.adminOrigin !== undefined ? options.adminOrigin : (options.session.adminOrigin ?? null);
    if (win.parent !== win && typeof at === "string" && at.length > 0) {
      const ready: ReadyMessage = { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: withoutSlotParam(win.location.pathname + win.location.search), features: [...STATIC_FEATURES] };
      win.parent.postMessage(ready, at);
    }
    return () => {
      uninstall();
      hide.remove();
    };
  }
  // A comparison frame (`compare=1`): its sheet hides the hints (changed regions are outlined instead).
  const comparingFrame = readSlotState(win)?.compare === true;
  if (comparingFrame) root.setAttribute("data-aronia-compare", "");
  const claim = () => void claimPreviewSlot(doc);
  const style = doc.createElement("style");
  style.textContent = OVERLAY_STYLE;
  doc.head.appendChild(style);

  const badge = doc.createElement("div");
  badge.id = "aronia-preview-badge";
  badge.setAttribute("data-aronia-ui", "");
  badge.setAttribute("role", "status");
  const label = doc.createElement("span");
  const expires = options.session.expiresAt ? ` · until ${new Date(options.session.expiresAt).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" })}` : "";
  label.textContent = `Preview · ${describeStack(options.session)}${expires}`;
  const exit = doc.createElement("a");
  const exitHref = () =>
    `${options.exitUrl ?? "/__aronia/preview/exit"}?path=${encodeURIComponent(withoutSlotParam(win.location.pathname + win.location.search))}${slot !== null ? `&slot=${slot}` : ""}`;
  exit.href = exitHref();
  exit.textContent = "Exit";
  badge.append(label, exit);
  // In the admin's frame (the stage) the admin shows the layer and its own way out, so the
  // badge, whose Exit would leave the frame's preview rather than the admin's view, is left out.
  const inFrame = win.parent !== win;
  const adminOrigin = options.adminOrigin !== undefined ? options.adminOrigin : (options.session.adminOrigin ?? null);
  const linked = inFrame && typeof adminOrigin === "string" && adminOrigin.length > 0;
  if (!linked) doc.body.appendChild(badge);

  // The layer the outlines of regions found from stega marks are drawn in: the overlay never writes to the page's own
  // elements for them (a framework renders those, and hydration must find them as it rendered them).
  const layer = doc.createElement("div");
  layer.id = "aronia-regions";
  layer.setAttribute("data-aronia-ui", "");
  layer.setAttribute("aria-hidden", "true");
  const hoverBox = doc.createElement("div");
  hoverBox.className = "aronia-mark-hover";
  layer.appendChild(hoverBox);
  // Over a link that holds a field (M17-C3): a plain click follows the link, so the hint says how to reach the field.
  const linkHint = doc.createElement("div");
  linkHint.className = "aronia-link-hint";
  layer.appendChild(linkHint);
  doc.body.appendChild(layer);
  const ignored = (node: Node): boolean => {
    const element = node.nodeType === 1 ? (node as Element) : node.parentElement;
    return element?.closest?.("[data-aronia-ui],script,style,noscript,template") != null;
  };
  const marks = new MarkIndex(doc, ignored);
  marks.scan(doc.body);
  /** The region found from a mark under the pointer; none where a `data-aronia` attribute holds the element (it wins). */
  const markAt = (event: Pick<MouseEvent, "target" | "clientX" | "clientY">): MarkRegion | null => {
    const target = event.target as Element | null;
    if (!target || typeof target.closest !== "function" || target.closest("[data-aronia]") || ignored(target)) return null;
    return marks.at(target, event.clientX, event.clientY);
  };
  /** The link a plain click follows (`a[href]` around the target), in the pane as on the site (M17-C3). */
  const linkAt = (target: EventTarget | null): Element | null => {
    const node = target as Node | null;
    const element = node && typeof node.nodeType === "number" ? (node.nodeType === 1 ? (node as Element) : node.parentElement) : null;
    if (!element || typeof element.closest !== "function" || ignored(element)) return null;
    return element.closest("a[href]");
  };
  /** The address of the region at an element with keyboard focus: the innermost `data-aronia` around it, else a mark's. */
  const refAt = (element: Element) => {
    const attributed = element.closest?.("[data-aronia]");
    if (attributed) return parseEditableRef(attributed.getAttribute("data-aronia"));
    const box = element.getBoundingClientRect();
    return marks.at(element, box.left + box.width / 2, box.top + box.height / 2)?.ref ?? null;
  };
  /** Places a box over the rects (in page coordinates, so it scrolls with the page). */
  const place = (box: HTMLElement, rects: readonly DOMRect[]) => {
    const left = Math.min(...rects.map((r) => r.left));
    const top = Math.min(...rects.map((r) => r.top));
    const right = Math.max(...rects.map((r) => r.right));
    const bottom = Math.max(...rects.map((r) => r.bottom));
    box.style.left = `${left + win.scrollX}px`;
    box.style.top = `${top + win.scrollY}px`;
    box.style.width = `${right - left}px`;
    box.style.height = `${bottom - top}px`;
  };
  let hovered: MarkRegion | null = null;
  // The link under the pointer that a plain click follows and that holds a field (its hint shows), and the last
  // pointer position, so pressing or releasing Alt redraws without the pointer moving.
  let hoveredLink: Element | null = null;
  // The link a tap selected instead of following it (`open: "tap"`): another tap on it follows it.
  let tapped: Element | null = null;
  let pointer: Pick<MouseEvent, "target" | "clientX" | "clientY"> | null = null;
  let altHeld = false;
  const drawLinkHint = () => {
    const on = hoveredLink !== null && hoveredLink.isConnected && root.hasAttribute("data-aronia-overlay");
    if (on) {
      const rects = [...hoveredLink!.getClientRects()];
      const last = rects[rects.length - 1] ?? hoveredLink!.getBoundingClientRect();
      linkHint.textContent = hoveredLink === tapped ? (fields?.messages?.followHint ?? "Tap again to follow the link") : (fields?.messages?.linkHint ?? "Alt-click to open its field");
      // Beside the link's last line, so it covers no text of the lines around it; below it where the line has no room.
      const width = linkHint.offsetWidth;
      const room = root.clientWidth - 4;
      const beside = last.right + 8 + width <= room;
      linkHint.style.left = `${(beside ? last.right + 8 : Math.max(4, Math.min(last.left, room - width))) + win.scrollX}px`;
      linkHint.style.top = `${(beside ? last.top + (last.height - linkHint.offsetHeight) / 2 : last.bottom + 4) + win.scrollY}px`;
    }
    linkHint.toggleAttribute("data-on", on);
  };
  const drawHover = () => {
    const on = hovered !== null && hovered.element.isConnected && root.hasAttribute("data-aronia-overlay");
    if (on) place(hoverBox, marks.boxes(hovered!));
    hoverBox.toggleAttribute("data-on", on);
    root.toggleAttribute("data-aronia-mark-hover", on);
  };
  /** What the pointer is over: on a link a plain click follows (no Alt), no region shows, only the link's hint. */
  const updateHover = (at: Pick<MouseEvent, "target" | "clientX" | "clientY">, alt: boolean) => {
    pointer = at;
    const tap = fields?.open === "tap";
    const link = linked && !quiet() && !alt && editing === null && !pointing && !tap ? linkAt(at.target) : null;
    const holdsField = link !== null && (link.closest("[data-aronia]") !== null || markAt(at) !== null || marks.at(link, at.clientX, at.clientY) !== null);
    root.toggleAttribute("data-aronia-link-hover", link !== null);
    const nextLink = tap ? tapped : holdsField ? link : null;
    if (nextLink !== hoveredLink) {
      hoveredLink = nextLink;
      drawLinkHint();
    }
    const region = link !== null || quiet() ? null : markAt(at);
    if (region === hovered) return;
    hovered = region;
    drawHover();
  };
  const onPointerMove = (event: MouseEvent) => {
    altHeld = event.altKey;
    updateHover(event, event.altKey);
  };
  /** The page rendered anew under a resting pointer: what it is over is looked up again (the old link may be gone). */
  const refreshHover = () => {
    if (pointer === null) return;
    const at = typeof doc.elementFromPoint === "function" ? doc.elementFromPoint(pointer.clientX, pointer.clientY) : null;
    if (at !== null) updateHover({ target: at, clientX: pointer.clientX, clientY: pointer.clientY }, altHeld);
    else if (hoveredLink !== null && !hoveredLink.isConnected) {
      hoveredLink = null;
      root.removeAttribute("data-aronia-link-hover");
      drawLinkHint();
    }
  };
  const onPointerOut = (event: MouseEvent) => {
    if (event.relatedTarget === null) {
      pointer = null;
      root.removeAttribute("data-aronia-link-hover");
      if (hoveredLink !== null) {
        hoveredLink = null;
        drawLinkHint();
      }
      if (hovered !== null) {
        hovered = null;
        drawHover();
      }
    }
  };
  // Text copied or dragged out of the frame goes without its marks (a selection that starts inside a mark too), so
  // it can't carry addresses into a field (the core drops any that still arrive).
  const writeClean = (data: DataTransfer | null): boolean => {
    const selection = win.getSelection();
    const text = selection?.toString() ?? "";
    if (!data || !needsCleaning(text)) return false;
    data.setData("text/plain", cleanSelectedText(text));
    if (selection && selection.rangeCount > 0) {
      const holder = doc.createElement("div");
      for (let i = 0; i < selection.rangeCount; i++) holder.appendChild(selection.getRangeAt(i).cloneContents());
      const walker = doc.createTreeWalker(holder, 4);
      for (let node = walker.nextNode(); node !== null; node = walker.nextNode()) (node as Text).data = cleanSelectedText((node as Text).data);
      data.setData("text/html", holder.innerHTML);
    }
    return true;
  };
  const onCopy = (event: ClipboardEvent) => {
    if (writeClean(event.clipboardData)) event.preventDefault();
  };
  // A drag keeps going (no preventDefault): its data is replaced with the cleaned selection.
  const onDragStart = (event: DragEvent) => {
    const selection = win.getSelection();
    if (selection && !selection.isCollapsed) writeClean(event.dataTransfer);
  };

  // Regions show on hover only where clicking one does something: in the admin's pane, or standing alone while Alt is
  // held (Alt-click copies the command). A preview tab of its own looks like the site otherwise.
  const showRegions = (on: boolean) => {
    if (on) root.setAttribute("data-aronia-overlay", linked ? "linked" : "alt");
    else root.removeAttribute("data-aronia-overlay");
  };
  showRegions(linked);
  // Transitions only once the outlines have their resting (transparent) colour: none on load.
  let settle = win.requestAnimationFrame(() => {
    settle = win.requestAnimationFrame(() => root.setAttribute("data-aronia-settled", ""));
  });
  const onAlt = (event: KeyboardEvent) => {
    if (!linked) showRegions(event.altKey);
    if (event.key === "Alt") {
      altHeld = event.type === "keydown";
      if (pointer !== null) updateHover(pointer, altHeld);
    }
    drawHover();
  };
  const onBlur = () => {
    if (!linked) showRegions(false);
    drawHover();
  };
  // Pointing (M22-A): the press and release before a click are the admin's too, so a router, menu or drag on the page that
  // acts on them does nothing (the window's capture phase, before any of the page's own listeners).
  const onPressWhilePointing = (event: Event) => {
    if (!pointing) return;
    event.preventDefault();
    event.stopPropagation();
  };
  // Where the press before a click began: dragged from there (selecting words), the click is no press on what is under it.
  // By the distance, not by what is selected: Chromium selects nothing on a page the admin draws scaled down.
  let pressedAt: { x: number; y: number } | null = null;
  const onPressed = (event: MouseEvent) => {
    pressedAt = { x: event.clientX, y: event.clientY };
  };
  const draggedTo = (event: MouseEvent): boolean => {
    const from = pressedAt;
    pressedAt = null;
    return from !== null && Math.hypot(event.clientX - from.x, event.clientY - from.y) > DRAGGED;
  };
  const onClick = (event: MouseEvent) => {
    const dragged = draggedTo(event);
    // Pointing (M22-A): the click is the admin's, never the page's (no link followed, no button pressed); a region's
    // goes to the admin as its focus and ends pointing, a click elsewhere waits for the next.
    if (pointing) {
      event.preventDefault();
      event.stopPropagation();
      const target = (event.target as Element | null)?.closest?.("[data-aronia]");
      const ref = target ? parseEditableRef(target.getAttribute("data-aronia")) : (markAt(event)?.ref ?? null);
      if (ref) pointAt(ref);
      return;
    }
    // A click inside the region being edited moves the caret (a link there doesn't navigate).
    if (editing && event.target instanceof Node && editing.element.contains(event.target)) {
      if ((event.target as Element).closest?.("a") || editing.element.closest("a")) event.preventDefault();
      event.stopPropagation();
      return;
    }
    // Browsing: the page is the person's, as on the site.
    if (linked && quiet()) return;
    // A link is followed, in the pane as on the site (M17-C3); Alt-click reaches the field it holds instead. On a phone
    // there is no Alt: a tap selects a field of the page's own entry, and another tap follows the link.
    const link = linked ? linkAt(event.target) : null;
    if (link !== null && !event.altKey && !tapSelects(event, link)) return;
    // An attributed region (the innermost `data-aronia` around the target), else one found from a stega mark.
    const target = (event.target as Element | null)?.closest?.("[data-aronia]");
    const ref = target ? parseEditableRef(target.getAttribute("data-aronia")) : (markAt(event)?.ref ?? null);
    if (!ref) {
      if (opened !== null) postRegion("away");
      // Alt-click on a link holding no field: taken anyway, so the browser doesn't download the linked page.
      if (event.altKey && link !== null) event.preventDefault();
      return;
    }
    if (linked) {
      // A disclosure (`<summary>`) still opens and closes; links and buttons don't act in the admin's pane.
      if (!(event.target as Element).closest?.("summary")) event.preventDefault();
      event.stopPropagation();
      if (dragged && !event.altKey) return;
      // At once, while the click still counts as the person's (the admin takes a focus only then). For a field the
      // page can edit, the admin waits out the double-click time itself and drops the focus when an edit starts
      // (M17-C3; before, the frame waited, and the admin could find the click no longer counting by then). A
      // double-click's second click sends nothing. Alt-click opens the field, where the admin opens fields over the page.
      // Another region takes a tapped link's place: the next tap on that link selects its field again.
      if (tapped !== null && link !== tapped) {
        hoveredLink = tapped = null;
        drawLinkHint();
      }
      // A third click's press took the keyboard back to the page: the field gets it again, with the word.
      const region = regionAt(event.target as Element, event);
      if (event.detail <= 1 || event.altKey) postFocus(ref, region, event.altKey, event);
      else if (event.detail > 2 && opened !== null) postFocus(ref, region, true, event);
      clicked = event.detail <= 1 && !event.altKey && editTargetAt(event.target as Element, event) !== null ? { event, until: event.timeStamp + TYPED_AT_ONCE_MS } : null;
      if (link !== null && link === tapped) {
        drawLinkHint();
        announce(linkHint.textContent);
      }
    } else if (event.altKey) {
      // Outside the admin: the command a developer or an agent runs to edit the field.
      event.preventDefault();
      const command = getCommand(ref);
      if (command === null) return;
      void win.navigator.clipboard?.writeText(command);
      label.textContent = `Copied: ${command}`;
    }
  };

  // Editing on the page (M17-C, `edit.ts`): the fields the admin takes from the page (its last `aronia:fields`), the
  // edit in place under way, and the live region that says when one starts and ends.
  let fields: FieldsMessage | null = null;
  let editing: InPlaceEdit | null = null;
  // The field the edit under way is for: an `aronia:fields` that no longer offers it ends the edit.
  let editingTarget: EditTarget | null = null;
  /** Ends the edit under way, cancelled: the page navigated, its element left the page, or the admin stopped taking it. */
  const cancelEdit = () => editing?.end("cancel");
  // Pointing (M22-A): the admin asked for the next region clicked or chosen with Enter.
  let pointing = false;
  // Browsing (`aronia:browse`): the regions are off, except while pointing.
  let browsing = false;
  const quiet = () => browsing && !pointing;
  const drawBrowsing = () => {
    root.toggleAttribute("data-aronia-browse", quiet());
    if (pointer !== null) updateHover(pointer, altHeld);
  };
  const startPointing = () => {
    if (pointing) return;
    pointing = true;
    drawBrowsing();
    cancelEdit();
    root.setAttribute("data-aronia-pointing", "");
    root.removeAttribute("data-aronia-link-hover");
    if (hoveredLink !== null) {
      hoveredLink = null;
      drawLinkHint();
    }
    if (pointer !== null) updateHover(pointer, altHeld);
  };
  /** Ends pointing; `tell`: the page ended it (Escape), so the admin hears it is off. */
  const stopPointing = (tell: boolean) => {
    if (!pointing) return;
    pointing = false;
    root.removeAttribute("data-aronia-pointing");
    drawBrowsing();
    if (tell) {
      const message: PointMessage = { type: "aronia:point", version: PREVIEW_PROTOCOL_VERSION, on: false };
      win.parent.postMessage(message, adminOrigin!);
    }
  };
  const pointAt = (ref: { entry: string; locale: string; path: string }) => {
    stopPointing(false);
    const message: FocusMessage = { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, ...ref };
    win.parent.postMessage(message, adminOrigin!);
  };
  const live = doc.createElement("div");
  live.id = "aronia-live";
  live.setAttribute("data-aronia-ui", "");
  live.setAttribute("role", "status");
  live.setAttribute("aria-live", "polite");
  doc.body.appendChild(live);
  const announce = (text: string) => {
    live.textContent = "";
    win.setTimeout(() => (live.textContent = text), 50);
  };
  // Fields opened over the page (M23, docs/spec/07-frontend.md#fields-opened-over-the-page): the region whose field the
  // admin has open, what it last heard of its place, and the region last clicked (of several with one address, the one
  // the person means).
  type Ref = { entry: string; locale: string; path: string };
  let opened: Ref | null = null;
  let openedSaid: string | null = null;
  let openedRect: RegionRect | null = null;
  let meant: { ref: Ref; region: Element | MarkRegion } | null = null;
  /** The page's height as the person chose the region: a drawer may take some of it before the admin says what opened. */
  let meantIn: number | null = null;
  const isMark = (region: Element | MarkRegion): region is MarkRegion => !("nodeType" in region);
  const rectOf = (region: Element | MarkRegion): RegionRect | null => {
    const rects = (isMark(region) ? marks.boxes(region) : [region.getBoundingClientRect()]).filter((r) => r.width > 0 && r.height > 0);
    return unite(rects.map((r) => ({ x: r.left, y: r.top, width: r.width, height: r.height })));
  };
  /** The region at an element: the innermost `data-aronia` around it, else the one a mark makes there. */
  const regionAt = (element: Element, event?: MouseEvent): Element | MarkRegion | null => {
    const attributed = element.closest?.("[data-aronia]");
    if (attributed) return attributed;
    if (event) return markAt(event);
    const box = element.getBoundingClientRect();
    return marks.at(element, box.left + box.width / 2, box.top + box.height / 2);
  };
  /** `at`: the click it comes from, for where in the text it was. */
  const postFocus = (ref: Ref, region: Element | MarkRegion | null, open: boolean, at?: MouseEvent) => {
    const opens = fields?.open !== undefined;
    if (opens && region !== null) {
      meant = { ref, region };
      meantIn = win.innerHeight;
    }
    const caret = at === undefined || region === null ? null : placeAt(isMark(region) ? region.element : region, at.clientX, at.clientY, at.detail > 1);
    const message: FocusMessage = {
      type: "aronia:focus",
      version: PREVIEW_PROTOCOL_VERSION,
      ...ref,
      ...(caret === null ? {} : { caret }),
      ...(opens ? { rect: region === null ? null : rectOf(region) } : {}),
      ...(opens && open ? { open: true } : {}),
    };
    win.parent.postMessage(message, adminOrigin!);
  };
  /** Where the open field's region is: the one the person clicked, else the nearest to it with its address (a render replaced it), else what is inside its path. */
  const findOpened = (ref: Ref): RegionRect | null => {
    if (meant !== null && meant.ref.entry === ref.entry && meant.ref.path === ref.path) {
      const { region } = meant;
      if (isMark(region) ? marks.all().includes(region) : region.isConnected && parseEditableRef(region.getAttribute("data-aronia"))?.path === ref.path) return rectOf(region);
    }
    const found = regionsFor(ref.entry, ref.path).flatMap(({ path, region }) => {
      const rect = rectOf(region);
      return rect ? [{ path, region, rect }] : [];
    });
    const own = found.filter((r) => r.path === ref.path);
    if (own.length === 0) return unite(found.map((r) => r.rect));
    const from = openedRect ?? own[0]!.rect;
    const away = (r: RegionRect) => Math.hypot(r.x - from.x, r.y - from.y);
    const nearest = own.reduce((best, r) => (away(r.rect) < away(best.rect) ? r : best));
    meant = { ref, region: nearest.region };
    return nearest.rect;
  };
  const postRegion = (ended?: "away" | "escape") => {
    if (!linked || opened === null) return;
    const rect = findOpened(opened);
    const said = JSON.stringify(rect);
    if (ended === undefined && said === openedSaid) return;
    openedSaid = said;
    if (rect) openedRect = rect;
    const message: RegionMessage = { type: "aronia:region", version: PREVIEW_PROTOCOL_VERSION, ...opened, rect, ...(ended ? { ended } : {}) };
    win.parent.postMessage(message, adminOrigin);
  };
  /** A double-click or Enter on a region that isn't edited in place: the admin opens its field, where it opens fields. */
  const openRegion = (element: Element, event?: MouseEvent): boolean => {
    if (fields?.open === undefined || ignored(element) || linkAt(element) !== null) return false;
    const region = regionAt(element, event);
    const ref = region === null ? null : isMark(region) ? region.ref : parseEditableRef(region.getAttribute("data-aronia"));
    if (!ref) return false;
    postFocus(ref, region, true, event);
    return true;
  };
  /**
   * Whether a tap on a link selects the field it holds instead of following it: only where the admin asked for taps, for
   * a field of the page's own entry (menus and cards of other entries are followed as ever), and only the first tap, so
   * the link stays one tap away. A double tap's second click is the same choice, not a second one.
   */
  const tapSelects = (event: MouseEvent, link: Element): boolean => {
    if (fields?.open !== "tap") return false;
    if (tapped === link && event.detail <= 1) {
      tapped = null;
      return false;
    }
    const region = regionAt(event.target as Element, event);
    const ref = region === null ? null : isMark(region) ? region.ref : parseEditableRef(region.getAttribute("data-aronia"));
    if (!ref || ref.entry !== fields.entry || (fields.locale !== null && ref.locale !== fields.locale)) return false;
    tapped = link;
    hoveredLink = link;
    return true;
  };
  /** The region at an element that can be edited in place (a region found from a mark under the pointer, or at the element). */
  const editTargetAt = (element: Element | null, event?: MouseEvent) => {
    // A link's text isn't edited in place: a click on it follows it (M17-C3), so its field is edited in the form.
    if (!linked || element === null || ignored(element) || linkAt(element) !== null) return null;
    const region = element.closest?.("[data-aronia]") ? null : event ? markAt(event) : marks.at(element, 0, 0);
    return findEditTarget(element, region, fields);
  };
  const startEdit = (element: Element, event?: MouseEvent): boolean => {
    if (editing !== null || pointing) return false;
    const target = editTargetAt(element, event);
    if (!target) return false;
    if (target.placeholder === true) memory.rememberHint(target.node, target.element);
    const address = patchAddress(target.ref.entry, fields?.locale ?? null, target.ref.path);
    const release = holdRefreshes(doc);
    const edit = new InPlaceEdit({
      doc,
      target,
      messages: fields?.messages ?? {},
      announce,
      ...(event ? { point: { x: event.clientX, y: event.clientY, select: event.detail > 1 } } : {}),
      post: (phase, value) => {
        const message: EditMessage = { type: "aronia:edit", version: PREVIEW_PROTOCOL_VERSION, entry: target.ref.entry, locale: target.ref.locale, path: target.ref.path, value, phase };
        win.parent.postMessage(message, adminOrigin!);
      },
      onEnd: ({ value, node, lead, trail }) => {
        editing = null;
        editingTarget = null;
        release();
        // The node holds the field's value: it follows the form's patches from here, as one patched does (unless a
        // re-render took it off the page).
        memory.remember(address, edit.startValue, value);
        if (node.isConnected) {
          memory.take(node, address, lead, trail);
          marks.scan(node);
        }
        redraw();
      },
    });
    editing = edit;
    editingTarget = target;
    hovered = null;
    drawHover();
    edit.start();
    return true;
  };
  const onDoubleClick = (event: MouseEvent) => {
    if (pointing) {
      event.preventDefault();
      event.stopPropagation();
      return;
    }
    if (!linked || editing !== null) return;
    const target = event.target as Element | null;
    if (target === null) return;
    const edits = startEdit(target, event);
    if (edits || openRegion(target, event)) {
      // The word a double-click selects isn't what the person is after when the field opens elsewhere.
      if (!edits) win.getSelection()?.removeAllRanges();
      event.preventDefault();
      event.stopPropagation();
    }
  };
  // Typing right after a click on a field the page can edit: the admin still waits for a second click, so the field is edited
  // in place from where the click was, and the key pressed goes into it.
  let clicked: { event: MouseEvent; until: number } | null = null;
  const onTypedAtOnce = (event: KeyboardEvent) => {
    const from = clicked;
    if (from === null || event.key === "Shift") return;
    clicked = null;
    if (event.key.length !== 1 || event.ctrlKey || event.metaKey || event.altKey || event.isComposing || event.timeStamp > from.until || opened !== null) return;
    if (from.event.target instanceof Element && from.event.target.isConnected) startEdit(from.event.target, from.event);
  };
  // Enter on a region with keyboard focus edits it in place; on a link it follows the link, as on the site (M17-C3).
  // Alt+Enter focuses the field of the region with keyboard focus (a link included) in the form.
  const onEnterKey = (event: KeyboardEvent) => {
    if (pointing && !event.isComposing) {
      if (event.key === "Escape") {
        event.preventDefault();
        event.stopPropagation();
        stopPointing(true);
        return;
      }
      if (event.key === "Enter") {
        // Enter on the region with keyboard focus points at it; a link isn't followed.
        event.preventDefault();
        event.stopPropagation();
        const active = doc.activeElement;
        const ref = active && active !== doc.body && !ignored(active) ? refAt(active) : null;
        if (ref) pointAt(ref);
        return;
      }
    }
    if (event.key === "Escape" && opened !== null && editing === null && !event.isComposing && !event.defaultPrevented) {
      postRegion("escape");
      return;
    }
    if (!linked || editing !== null || event.key !== "Enter" || event.ctrlKey || event.metaKey || event.shiftKey || event.isComposing) return;
    const active = doc.activeElement;
    if (!active || active === doc.body || ignored(active)) return;
    if (event.altKey) {
      const ref = refAt(active);
      if (ref) {
        event.preventDefault();
        event.stopPropagation();
        postFocus(ref, regionAt(active), true);
      }
      return;
    }
    if (active.matches("summary,input,select,textarea")) return;
    if (startEdit(active) || openRegion(active)) {
      event.preventDefault();
      event.stopPropagation();
    }
  };

  // The admin's last highlight, applied again when the page renders anew (a refresh replaces elements).
  let current: HighlightMessage | null = null;
  // The regions found from marks that are highlighted, outlined in the layer (placed again on scroll and resize).
  let lit: MarkRegion[] = [];
  const drawLit = () => {
    const boxes = [...layer.querySelectorAll(".aronia-mark-highlight")];
    lit = lit.filter((region) => region.element.isConnected);
    lit.forEach((region, i) => {
      let box = boxes[i] as HTMLElement | undefined;
      if (!box) {
        box = doc.createElement("div");
        box.className = "aronia-mark-highlight";
        layer.appendChild(box);
      }
      place(box, marks.boxes(region));
    });
    for (const box of boxes.slice(lit.length)) box.remove();
  };
  /**
   * The regions of a field (its own and those inside it; of the whole entry without a path), in the page's order: the
   * `data-aronia` ones, then those from marks that no attribute holds. A field without one: the closest region it is in.
   */
  const regionsFor = (entry: string, field: string | undefined): { path: string; region: Element | MarkRegion }[] => {
    const regions: { path: string; region: Element | MarkRegion }[] = [];
    for (const element of doc.querySelectorAll("[data-aronia]")) {
      const ref = parseEditableRef(element.getAttribute("data-aronia"));
      if (ref && ref.entry === entry) regions.push({ path: ref.path, region: element });
    }
    // Regions found from marks, where no attribute holds them (an attribute wins for its element and what it holds).
    for (const mark of marks.all()) {
      if (mark.ref.entry === entry && !mark.element.closest("[data-aronia]")) regions.push({ path: mark.ref.path, region: mark });
    }
    if (field === undefined) return regions;
    const matched = regions.filter((r) => pathWithin(r.path, field));
    if (matched.length > 0) return matched;
    // No region for the field itself: the closest region it is inside (a component's field in a region of its list).
    const around = regions.filter((r) => pathWithin(field, r.path));
    const longest = Math.max(0, ...around.map((r) => r.path.length));
    return around.filter((r) => r.path.length === longest);
  };
  const apply = (scroll: boolean) => {
    for (const element of doc.querySelectorAll(".aronia-highlight")) element.classList.remove("aronia-highlight");
    lit = [];
    if (current === null || current.entry === null) {
      drawLit();
      return;
    }
    const matched = regionsFor(current.entry, current.path);
    for (const { region } of matched) {
      if (isMark(region)) lit.push(region);
      else region.classList.add("aronia-highlight");
    }
    drawLit();
    if (scroll && matched[0] && !openInView()) intoView(matched[0].region, "smooth");
  };
  /** The highlight is the open field's, whose region shows: the page stays where the person has it, with the field beside it. */
  const openInView = (): boolean => {
    if (opened === null || current === null || current.entry !== opened.entry || current.path !== opened.path) return false;
    const rect = findOpened(opened);
    return rect !== null && rect.y < win.innerHeight && rect.y + rect.height > 0 && rect.x < win.innerWidth && rect.x + rect.width > 0;
  };
  const intoView = (region: Element | MarkRegion, behavior: ScrollBehavior) => {
    const element = (isMark(region) ? region.element : region) as Element & { scrollIntoView?: (o?: ScrollIntoViewOptions) => void };
    const still = typeof win.matchMedia === "function" && win.matchMedia("(prefers-reduced-motion: reduce)").matches;
    element.scrollIntoView?.({ block: "nearest", behavior: still ? "auto" : behavior });
  };
  // Comparing two frames (M24, `compare.ts`): the admin's outlines of a changeset's changed regions, kept as a set of
  // their own (apart from the highlight) and drawn again after each render; where the page is when the person scrolls it
  // (`aronia:scroll`, only once the admin sent an outline, its opt-in); and scrolling to where the other frame is.
  let outline: OutlineMessage | null = null;
  let comparing = false;
  /** Every region in document order with which of its address it is: `data-aronia` elements first at a tie, then marks. */
  const allRegions = (): { entry: string; path: string; occurrence: number; region: Element | MarkRegion; element: Element }[] => {
    const list: { entry: string; path: string; region: Element | MarkRegion; element: Element }[] = [];
    for (const element of doc.querySelectorAll("[data-aronia]")) {
      const ref = parseEditableRef(element.getAttribute("data-aronia"));
      if (ref && !ignored(element)) list.push({ entry: ref.entry, path: ref.path, region: element, element });
    }
    for (const mark of marks.all()) list.push({ entry: mark.ref.entry, path: mark.ref.path, region: mark, element: mark.element });
    // Stable: a mark in an attributed element's own text comes after it.
    list.sort((a, b) => (a.element === b.element ? 0 : a.element.compareDocumentPosition(b.element) & 4 ? -1 : 1));
    const seen = new Map<string, number>();
    return list.map((r) => {
      const key = `${r.entry}\u0000${r.path}`;
      const occurrence = seen.get(key) ?? 0;
      seen.set(key, occurrence + 1);
      return { ...r, occurrence };
    });
  };
  type Placed = ReturnType<typeof allRegions>[number];
  /** The elements that hold another region's element (a rich-text field's whole region): they carry no fingerprint. */
  const holders = (regions: readonly Placed[]): Set<Element> => {
    const own = new Set(regions.map((r) => r.element));
    const held = new Set<Element>();
    for (const element of own) {
      for (let up = element.parentElement; up !== null; up = up.parentElement) {
        if (own.has(up)) held.add(up);
      }
    }
    return held;
  };
  const textOf = (r: Placed, held: Set<Element>): string | null => {
    if (held.has(r.element)) return null;
    const region = r.region;
    const text = isMark(region) && !region.opens && region.node !== null ? region.node.data.slice(region.start, region.end) : r.element.textContent ?? "";
    const print = fingerprint(text);
    return print.length > 0 ? print : null;
  };
  /** The regions of an outlined entry, in the page's order: at its changed paths (inside them, else the closest around each). */
  const outlinedRegions = (want: { entry: string; paths?: string[] }, regions: readonly Placed[]): Placed[] => {
    const mine = regions.filter((r) => r.entry === want.entry);
    const matched =
      want.paths === undefined
        ? mine
        : want.paths.flatMap((path) => {
            const inside = mine.filter((r) => pathWithin(r.path, path));
            if (inside.length > 0) return inside;
            const around = mine.filter((r) => pathWithin(path, r.path));
            const longest = Math.max(0, ...around.map((r) => r.path.length));
            return around.filter((r) => r.path.length === longest);
          });
    // One region per element that no other outlined region of the entry holds, in the page's order.
    const chosen = new Set(matched.map((r) => r.element));
    // A set, not `matched.includes`: this runs on every mutation frame and scroll, over every region of the page.
    const outlined = new Set(matched);
    const seen = new Set<Element | MarkRegion>();
    return regions.filter((r) => {
      if (!outlined.has(r) || seen.has(r.region)) return false;
      seen.add(r.region);
      for (let up = r.element.parentElement; up !== null; up = up.parentElement) if (chosen.has(up)) return false;
      return true;
    });
  };
  /**
   * What each outline box covers, kept from the last full draw: scrolling only re-measures the regions already found
   * (the page is searched again on an outline change, a mutation and a resize), so a page with many regions stays cheap.
   */
  let outlineTargets: { entry: string; region: Element | MarkRegion; box: HTMLElement }[] = [];
  let outlineLabels: { entry: string; label: HTMLElement }[] = [];
  const rectsOfRegion = (region: Element | MarkRegion): DOMRect[] => {
    if (isMark(region)) return marks.boxes(region).filter((x) => x.width > 0 && x.height > 0);
    return region.isConnected ? [region.getBoundingClientRect()].filter((x) => x.width > 0 && x.height > 0) : [];
  };
  /** Places the boxes and labels found by the last full draw where their regions are now (a sticky element moves with a page scroll). */
  const placeOutlines = () => {
    if (outline === null || outlineTargets.length === 0) return;
    const topOf = new Map<string, DOMRect[]>();
    for (const target of outlineTargets) {
      const rects = rectsOfRegion(target.region);
      if (rects.length === 0) {
        target.box.style.display = "none";
        continue;
      }
      if (target.box.style.display === "none") target.box.style.removeProperty("display");
      place(target.box, rects);
      const top = Math.min(...rects.map((x) => x.top));
      const first = topOf.get(target.entry);
      if (first === undefined || top < Math.min(...first.map((x) => x.top))) topOf.set(target.entry, rects);
    }
    for (const { entry, label } of outlineLabels) {
      const first = topOf.get(entry);
      if (first === undefined) {
        label.style.display = "none";
        continue;
      }
      if (label.style.display === "none") label.style.removeProperty("display");
      const top = Math.min(...first.map((x) => x.top)) + win.scrollY;
      const right = Math.max(...first.map((x) => x.right)) + win.scrollX;
      const left = Math.min(...first.map((x) => x.left)) + win.scrollX;
      const above = top - label.offsetHeight - 6;
      label.toggleAttribute("data-inside", above < 0);
      label.style.left = `${Math.max(left, right - label.offsetWidth)}px`;
      label.style.top = `${above < 0 ? top + 4 : above}px`;
    }
  };
  /** Block-level elements whose text a changed block or table row can name, inside a field's region (one scan of it). */
  const BLOCK_TAGS = new Set(["P", "H1", "H2", "H3", "H4", "H5", "H6", "PRE", "BLOCKQUOTE", "UL", "OL", "TABLE"]);
  const blockElements = (entry: string, path: string, regions: readonly Placed[]): Element[] => {
    const mine = [...new Set(regions.filter((r) => r.entry === entry && r.path === path).map((r) => r.element))].filter((el) => el.isConnected);
    // The field's own region(s) hold the blocks: keep those that no other region of the field holds (linear in the page).
    const own = new Set(mine);
    const top = mine.filter((el) => {
      for (let up = el.parentElement; up !== null; up = up.parentElement) if (own.has(up)) return false;
      return true;
    });
    const out: Element[] = [];
    const seen = new Set<Element>();
    const add = (el: Element) => {
      if (seen.has(el)) return;
      seen.add(el);
      out.push(el);
      if (el.tagName === "TABLE") for (const row of el.querySelectorAll("tr")) if (!seen.has(row)) (seen.add(row), out.push(row));
    };
    const selector = "p,h1,h2,h3,h4,h5,h6,pre,blockquote,ul,ol,table";
    for (const host of top) {
      if (BLOCK_TAGS.has(host.tagName)) {
        add(host);
        continue;
      }
      for (const el of host.querySelectorAll(selector)) {
        let topLevel = true;
        for (let up = el.parentElement; up !== null && up !== host; up = up.parentElement) {
          if (BLOCK_TAGS.has(up.tagName)) {
            topLevel = false;
            break;
          }
        }
        if (topLevel) add(el);
      }
    }
    return out;
  };
  /** A field's block elements by their text's fingerprint, in document order (linear in the field's size). */
  const blockIndex = (entry: string, path: string, regions: readonly Placed[]): Map<string, Element[]> => {
    const index = new Map<string, Element[]>();
    for (const el of blockElements(entry, path, regions)) {
      const text = fingerprint(el.textContent ?? "");
      if (text.length === 0) continue;
      const list = index.get(text);
      if (list) list.push(el);
      else index.set(text, [el]);
    }
    return index;
  };
  const findBlock = (entry: string | undefined, block: OutlineBlock, regions: readonly Placed[]): Element | null => {
    const entries = entry !== undefined ? [entry] : [...new Set(regions.filter((r) => r.path === block.path).map((r) => r.entry))];
    for (const at of entries) {
      const el = blockIndex(at, block.path, regions).get(block.text)?.[block.occurrence];
      if (el) return el;
    }
    return null;
  };
  const drawOutlines = () => {
    for (const box of [...layer.querySelectorAll(".aronia-compare-outline,.aronia-compare-label")]) box.remove();
    outlineTargets = [];
    outlineLabels = [];
    if (outline === null || outline.entries.length === 0) return;
    const regions = allRegions();
    for (const want of outline.entries) {
      // A region found twice (an attribute and the mark in its own text, two changed paths of one component) is drawn once.
      const drawn = new Set<string>();
      const before = outlineTargets.length;
      const addTarget = (entry: string, region: Element | MarkRegion, style: { block?: boolean; current?: boolean; fallback?: boolean } = {}) => {
        const rects = rectsOfRegion(region);
        if (rects.length === 0) return;
        const key = rects.map((x) => `${Math.round(x.left)},${Math.round(x.top)},${Math.round(x.width)},${Math.round(x.height)}`).join(";");
        if (drawn.has(key)) return;
        drawn.add(key);
        const box = doc.createElement("div");
        box.className = "aronia-compare-outline";
        box.setAttribute("data-style", outline!.style);
        box.setAttribute("data-entry", entry);
        if (style.block === true) box.setAttribute("data-block", "");
        if (style.current === true) box.setAttribute("data-current", "");
        if (style.fallback === true) box.setAttribute("data-fallback", "");
        layer.appendChild(box);
        place(box, rects);
        outlineTargets.push({ entry, region, box });
      };
      const blocks = want.blocks ?? [];
      const blockPaths = new Set(blocks.map((b) => b.path));
      const pathFilter = want.paths === undefined ? (blocks.length > 0 ? [] : undefined) : want.paths.filter((p) => !blockPaths.has(p));
      const normal = pathFilter === undefined ? outlinedRegions(want, regions) : pathFilter.length > 0 ? outlinedRegions({ entry: want.entry, paths: pathFilter }, regions) : [];
      for (const r of normal) {
        const current = want.currentPath !== undefined && pathWithin(r.path, want.currentPath);
        addTarget(want.entry, r.region, { current });
      }
      if (blocks.length > 0) {
        const indexes = new Map<string, Map<string, Element[]>>();
        const indexOf = (path: string) => {
          let index = indexes.get(path);
          if (!index) {
            index = blockIndex(want.entry, path, regions);
            indexes.set(path, index);
          }
          return index;
        };
        const missing = new Map<string, boolean>();
        blocks.forEach((block, i) => {
          const el = indexOf(block.path).get(block.text)?.[block.occurrence];
          if (el) addTarget(want.entry, el, { block: true, current: want.current === i });
          else missing.set(block.path, (missing.get(block.path) ?? false) || want.current === i);
        });
        for (const [path, current] of missing) {
          for (const r of outlinedRegions({ entry: want.entry, paths: [path] }, regions)) addTarget(want.entry, r.region, { current, fallback: true });
        }
      }
      const text = outline.labels[want.entry];
      if (text !== undefined && text.length > 0 && outlineTargets.length > before) {
        // One label per entry, above its first region's right end (clear of the text a region usually starts with, as a
        // name above a bio), inside it only where there is no room above (the page's top edge).
        const label = doc.createElement("div");
        label.className = "aronia-compare-label";
        label.setAttribute("data-style", outline.style);
        label.setAttribute("data-entry", want.entry);
        label.textContent = text;
        layer.appendChild(label);
        outlineLabels.push({ entry: want.entry, label });
      }
    }
    placeOutlines();
  };
  const line = () => win.innerHeight * REFERENCE_LINE;
  const scrollRange = () => Math.max(1, root.scrollHeight - win.innerHeight);
  // A region in a sticky or fixed element doesn't scroll with the page, so it can't anchor what two pages share.
  const stickyCache = new WeakMap<Element, boolean>();
  const isStickyOrFixed = (element: Element): boolean => {
    const known = stickyCache.get(element);
    if (known !== undefined) return known;
    let found = false;
    for (let at: Element | null = element; at !== null && at !== doc.documentElement; at = at.parentElement) {
      const position = win.getComputedStyle(at).position;
      if (position === "sticky" || position === "fixed") {
        found = true;
        break;
      }
    }
    stickyCache.set(element, found);
    return found;
  };
  /** Every region on the page as anchors measure it: the viewport's coordinates, with its text's fingerprint. */
  const placed = (): PlacedRegion[] => {
    const regions = allRegions();
    const held = holders(regions);
    return regions.flatMap((r) => {
      if (isStickyOrFixed(r.element)) return [];
      const rect = rectOf(r.region);
      return rect ? [{ entry: r.entry, path: r.path, occurrence: r.occurrence, text: textOf(r, held), top: rect.y, height: rect.height }] : [];
    });
  };
  /** Where the page is: every region near the reference line, with the pixels from its top to the line, and how far down it is. */
  const position = (): { anchors: ScrollAnchor[]; ratio: number } => ({
    anchors: anchorsAt(placed(), line()),
    ratio: Math.min(1, Math.max(0, win.scrollY / scrollRange())),
  });
  // The person's own gestures in this frame: only scrolling shortly after one is theirs (a scroll the admin asked for isn't).
  let gestureAt = Number.NEGATIVE_INFINITY;
  const onGesture = () => {
    gestureAt = Date.now();
    // The person takes over: a scroll asked for isn't applied again under them.
    settling = null;
  };
  let scrollQueued = false;
  // Where a scroll this overlay made left the page: the scroll events it causes are said to no one.
  let madeAt: number | null = null;
  const postScroll = () => {
    if (!linked || !comparing || scrollQueued || Date.now() - gestureAt > GESTURE_MS) return;
    if (madeAt !== null && Math.abs(win.scrollY - madeAt) < 1) return;
    madeAt = null;
    scrollQueued = true;
    win.requestAnimationFrame(() => {
      scrollQueued = false;
      const message: ScrollMessage = { type: "aronia:scroll", version: PREVIEW_PROTOCOL_VERSION, ...position() };
      win.parent.postMessage(message, adminOrigin!);
    });
  };
  /**
   * Scrolls so the reference line is where the other frame's is, by the anchors both pages share (`lineTarget`), else to
   * the ratio. With an entry, its first outlined region (else its first region) comes into view instead, near the top; a
   * page without one stays where it is.
   */
  const scrollToPosition = (target: ScrollToMessage) => {
    let top: number | null = null;
    if (target.entry !== undefined || target.block !== undefined) {
      const regions = allRegions();
      if (target.block !== undefined) {
        const el = findBlock(target.entry, target.block, regions);
        const rect = el ? rectOf(el) : null;
        if (el && rect !== null) top = win.scrollY + rect.y - win.innerHeight * REVEAL_LINE;
        else if (target.entry !== undefined && target.block.path.length > 0) {
          const field = outlinedRegions({ entry: target.entry, paths: [target.block.path] }, regions);
          const at = field.map((r) => rectOf(r.region)).find((r) => r !== null) ?? null;
          if (at !== null) top = win.scrollY + at.y - win.innerHeight * REVEAL_LINE;
        }
      }
      if (top === null && target.entry !== undefined) {
        const want = outline?.entries.find((e) => e.entry === target.entry);
        if (target.path !== undefined && target.path.length > 0) {
          const field = [...(want ? outlinedRegions({ entry: target.entry, paths: [target.path] }, regions) : []), ...regions.filter((r) => r.entry === target.entry && r.path === target.path)];
          const at = field.map((r) => rectOf(r.region)).find((r) => r !== null) ?? null;
          if (at !== null) top = win.scrollY + at.y - win.innerHeight * REVEAL_LINE;
        }
        if (top === null) {
          const found = [...(want ? outlinedRegions(want, regions) : []), ...regions.filter((r) => r.entry === target.entry)];
          for (const r of found) {
            const rect = rectOf(r.region);
            if (rect === null) continue;
            top = win.scrollY + rect.y - win.innerHeight * REVEAL_LINE;
            break;
          }
        }
      }
      if (top === null) return;
    } else {
      const shift = lineTarget(target.anchors, placed(), line());
      top = shift === null ? target.ratio * scrollRange() : win.scrollY + shift;
    }
    const next = Math.max(0, Math.min(Math.round(top), root.scrollHeight - win.innerHeight));
    // At once, never smoothly (a site's `scroll-behavior: smooth` included), and no gesture of the person's in this frame.
    gestureAt = Number.NEGATIVE_INFINITY;
    win.scrollTo({ top: next, left: win.scrollX, behavior: "instant" as ScrollBehavior });
    madeAt = win.scrollY;
  };
  // A scroll asked for is applied again while the page resizes for a moment after (images that load late move it).
  let settling: { target: ScrollToMessage; until: number } | null = null;
  const resizes =
    typeof win.ResizeObserver === "function"
      ? new win.ResizeObserver(() => {
          if (settling === null) return;
          if (Date.now() > settling.until) settling = null;
          else scrollToPosition(settling.target);
          if (outline !== null) redraw();
        })
      : null;
  resizes?.observe(doc.body);
  // The nodes `aronia:patch` wrote, by address (they keep taking patches for it), and the values each field had.
  const memory = new PatchMemory();
  const onMessage = (event: MessageEvent) => {
    // Only the admin the session names, from the window this page is framed in.
    if (!linked || event.origin !== adminOrigin || event.source !== win.parent) return;
    const patch = readPatch(event.data);
    if (patch) {
      // Never into the region being edited in place (its text is the person's, and the admin's patch came from it).
      applyPatch(doc, marks, patch, memory, (node) => editing !== null && editing.element.contains(node));
      return;
    }
    const point = readPoint(event.data);
    if (point) {
      if (point.on) startPointing();
      else stopPointing(false);
      return;
    }
    const browse = readBrowse(event.data);
    if (browse) {
      browsing = browse.on;
      if (browsing) cancelEdit();
      drawBrowsing();
      return;
    }
    const received = readFields(event.data, PREVIEW_PROTOCOL_VERSION);
    if (received) {
      fields = received;
      // A touch leaves what it last touched hovered: only the field the admin offers is outlined.
      root.toggleAttribute("data-aronia-taps", received.open === "tap");
      if (received.open !== "tap" && tapped !== null) {
        hoveredLink = tapped = null;
        drawLinkHint();
      }
      // Another entry or locale, read-only, a lease taken: the admin drops edits for a field it no longer offers.
      if (editingTarget !== null && !offers(received, editingTarget.ref)) cancelEdit();
      return;
    }
    const outlined = readOutline(event.data, PREVIEW_PROTOCOL_VERSION);
    if (outlined) {
      comparing = true;
      outline = outlined;
      drawOutlines();
      return;
    }
    const scrollTo = readScrollTo(event.data, PREVIEW_PROTOCOL_VERSION);
    if (scrollTo) {
      settling = { target: scrollTo, until: Date.now() + SETTLE_MS };
      scrollToPosition(scrollTo);
      return;
    }
    const open = readOpened(event.data);
    if (open) {
      opened = open.ref;
      openedSaid = openedRect = null;
      const { ref } = open;
      // Resized since the press, before this was heard (onResize knew of nothing open): the region is kept in view now.
      if (ref !== null && meant !== null && meant.ref.entry === ref.entry && meant.ref.path === ref.path && meantIn !== null && meantIn !== win.innerHeight) {
        findOpened(ref);
        intoView(meant.region, "auto");
      }
      meantIn = null;
      postRegion();
      return;
    }
    const message = readHighlight(event.data);
    if (!message) return;
    current = message;
    apply(true);
  };
  // The page renders anew (a refresh, a client-side navigation): the marks it added or changed are read, and the
  // admin's highlight and the hovered region are drawn again. The overlay's own nodes are left out.
  let pending = false;
  const redraw = () => {
    if (pending) return;
    pending = true;
    win.requestAnimationFrame(() => {
      pending = false;
      if (current !== null) apply(false);
      if (outline !== null) drawOutlines();
      if (hovered !== null && !hovered.element.isConnected) hovered = null;
      refreshHover();
      drawHover();
      postRegion();
    });
  };
  const observer =
    typeof win.MutationObserver === "function"
      ? new win.MutationObserver((records) => {
          // A re-render that replaced the region being edited (without a focusout): the edit can't go on.
          if (editing !== null && !editing.element.isConnected) cancelEdit();
          const relevant = records.filter((record) => !ignored(record.target));
          if (relevant.length === 0) return;
          marks.update(relevant);
          redraw();
        })
      : null;
  // Watched only where marks matter: in the admin's pane (where the reads carry them), or a page that had some at mount.
  if (linked || marks.found) observer?.observe(doc.body, { childList: true, subtree: true, characterData: true, attributes: true, attributeFilter: [...MARKED_ATTRIBUTES] });
  // The compare outlines are placed again at most once per animation frame, whether the page itself scrolled (a sticky
  // or fixed element's region moves with it) or an element inside it did.
  let outlineFrame: number | null = null;
  const placeOutlinesSoon = () => {
    if (outline === null || outlineFrame !== null) return;
    outlineFrame = win.requestAnimationFrame(() => {
      outlineFrame = null;
      placeOutlines();
    });
  };
  // Boxes are in page coordinates: a scroll inside the page (or of a fixed element) or a resize moves what they cover.
  const onScroll = (event?: Event) => {
    postRegion();
    // The page's own scrolling (not an element's inside it) is what the other frame follows.
    const target = event?.target as Node | null | undefined;
    const inner = target != null && target.nodeType === 1 && target !== root && target !== doc.body;
    if (!inner) postScroll();
    if (lit.length === 0 && hovered === null && hoveredLink === null && outline === null) return;
    win.requestAnimationFrame(() => {
      drawLit();
      drawHover();
      drawLinkHint();
    });
    placeOutlinesSoon();
  };
  // The page got another size while a field is open over it (a drawer, the keyboard): its region stays in view.
  const onResize = () => {
    if (opened !== null) {
      findOpened(opened);
      if (meant !== null) intoView(meant.region, "auto");
    }
    onScroll();
    if (outline !== null) win.requestAnimationFrame(drawOutlines);
  };
  // `aronia:ready` after the page loads and after every navigation inside it that keeps the page (a client-side
  // router's), so the admin knows which page the frame shows; the exit link follows the page too.
  let posted: string | null = null;
  const onNavigated = () => {
    const path = withoutSlotParam(win.location.pathname + win.location.search);
    exit.href = exitHref();
    if (!linked || path === posted) return;
    // A client-side navigation: the region being edited belongs to the page that was.
    if (posted !== null) cancelEdit();
    opened = meant = tapped = null;
    posted = path;
    const ready: ReadyMessage = { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path, features: [...PREVIEW_FEATURES] };
    win.parent.postMessage(ready, adminOrigin);
  };
  onNavigated();
  const navigation = (win as Window & { navigation?: EventTarget }).navigation;
  const history = win.history as History & { pushState: History["pushState"]; replaceState: History["replaceState"] };
  const pushState = history.pushState;
  const replaceState = history.replaceState;
  let pendingNav: number | undefined;
  const later = () => {
    win.clearTimeout(pendingNav);
    pendingNav = win.setTimeout(onNavigated, 0);
  };
  if (navigation?.addEventListener) {
    navigation.addEventListener("currententrychange", later);
  } else {
    // Without the Navigation API: the History API's calls, wrapped while the overlay is mounted.
    history.pushState = function (this: History, ...args: Parameters<History["pushState"]>) {
      pushState.apply(this, args);
      later();
    };
    history.replaceState = function (this: History, ...args: Parameters<History["replaceState"]>) {
      replaceState.apply(this, args);
      later();
    };
  }
  win.addEventListener("popstate", later);
  for (const type of PRESSES) win.addEventListener(type, onPressWhilePointing, true);
  doc.addEventListener("mousedown", onPressed, true);
  doc.addEventListener("click", onClick, true);
  doc.addEventListener("dblclick", onDoubleClick, true);
  doc.addEventListener("keydown", onTypedAtOnce, true);
  doc.addEventListener("keydown", onEnterKey, true);
  doc.addEventListener("mousemove", onPointerMove, true);
  doc.addEventListener("mouseout", onPointerOut, true);
  doc.addEventListener("copy", onCopy, true);
  doc.addEventListener("dragstart", onDragStart, true);
  win.addEventListener("scroll", onScroll, { capture: true, passive: true });
  win.addEventListener("resize", onResize);
  for (const type of GESTURES) win.addEventListener(type, onGesture, { capture: true, passive: true });
  win.addEventListener("message", onMessage);
  doc.addEventListener("keydown", onAlt, true);
  doc.addEventListener("keyup", onAlt, true);
  win.addEventListener("blur", onBlur);
  for (const type of ["pointerdown", "keydown"] as const) doc.addEventListener(type, claim, true);
  win.addEventListener("focus", claim);
  win.addEventListener("pageshow", claim);
  return () => {
    win.clearTimeout(pendingNav);
    observer?.disconnect();
    if (navigation?.removeEventListener) navigation.removeEventListener("currententrychange", later);
    else {
      history.pushState = pushState;
      history.replaceState = replaceState;
    }
    win.removeEventListener("popstate", later);
    editing?.end("cancel");
    for (const type of PRESSES) win.removeEventListener(type, onPressWhilePointing, true);
    doc.removeEventListener("mousedown", onPressed, true);
    doc.removeEventListener("click", onClick, true);
    doc.removeEventListener("dblclick", onDoubleClick, true);
    doc.removeEventListener("keydown", onTypedAtOnce, true);
    doc.removeEventListener("keydown", onEnterKey, true);
    doc.removeEventListener("mousemove", onPointerMove, true);
    doc.removeEventListener("mouseout", onPointerOut, true);
    doc.removeEventListener("copy", onCopy, true);
    doc.removeEventListener("dragstart", onDragStart, true);
    win.removeEventListener("scroll", onScroll, { capture: true });
    win.removeEventListener("resize", onResize);
    for (const type of GESTURES) win.removeEventListener(type, onGesture, { capture: true });
    resizes?.disconnect();
    root.removeAttribute("data-aronia-mark-hover");
    root.removeAttribute("data-aronia-taps");
    root.removeAttribute("data-aronia-link-hover");
    root.removeAttribute("data-aronia-pointing");
    root.removeAttribute("data-aronia-browse");
    win.removeEventListener("message", onMessage);
    doc.removeEventListener("keydown", onAlt, true);
    doc.removeEventListener("keyup", onAlt, true);
    win.removeEventListener("blur", onBlur);
    root.removeAttribute("data-aronia-overlay");
    win.cancelAnimationFrame(settle);
    if (outlineFrame !== null) win.cancelAnimationFrame(outlineFrame);
    root.removeAttribute("data-aronia-settled");
    if (comparingFrame) root.removeAttribute("data-aronia-compare");
    for (const type of ["pointerdown", "keydown"] as const) doc.removeEventListener(type, claim, true);
    win.removeEventListener("focus", claim);
    win.removeEventListener("pageshow", claim);
    uninstall();
    badge.remove();
    layer.remove();
    live.remove();
    style.remove();
  };
}
