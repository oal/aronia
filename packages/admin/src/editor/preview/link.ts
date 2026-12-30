// The preview pane's side of the preview protocol (docs/spec/13-admin.md#preview, 07-frontend.md#visual-editing): the
// preview link (the configured route with a preview token, the page's path and the admin's origin in the fragment, so
// the front end's overlay learns whom to talk to once the CMS confirms it), and the messages with the site in the
// pane's iframe: `aronia:ready` (with the overlay's features) and `aronia:focus` from it, `aronia:highlight` and, as a
// plain text field changes, `aronia:patch` to it (M17-B, docs/spec/07-frontend.md#editing-on-the-page), and since M17-C
// `aronia:fields` to it (the open form's fields it takes from the page) and `aronia:edit` from it (a region's text edited
// in place), each with the protocol's version, and since M22-A `aronia:point` to it (the next region clicked comes back as
// `aronia:focus`, for the assistant; the overlay says `aronia:point` with `on: false` when Escape ends it), and since M24
// (`compare`) `aronia:outline` and `aronia:scrollTo` to it and `aronia:scroll` from it, for two frames compared side by side
// (docs/spec/07-frontend.md#comparing-two-frames-m24). Paths are the form's own (`sections[k:7Hq2].headline`), the addresses `editable()` emits. Holds no rule.
import { readCaretPlace, type CaretPlace } from "../caretPlace.js";

/** The preview protocol's version, on every message (2 since M17; a message with another version is ignored). */
export const PROTOCOL_VERSION = 2;

/** The devices the pane shows the site as: a desktop, a tablet or a phone. */
export type DeviceWidth = "desktop" | "tablet" | "phone";

/** The widths the preview renders the site at (it is scaled down to fit, never shown at an in-between width). */
export const DEVICE_PIXELS: Readonly<Record<DeviceWidth, number>> = { desktop: 1280, tablet: 768, phone: 390 };

/** The preview route's origin (the one origin the admin's CSP lets it frame), or null for a template that isn't a URL. */
export function previewOrigin(template: string): string | null {
  try {
    return new URL(template.replace("{token}", "t")).origin;
  } catch {
    return null;
  }
}

/** More of what a preview link says (M24). */
export interface PreviewLinkOptions {
  /**
   * A picture of the page (`static=1` in the fragment): the frame's bridge opens no stream and its overlay draws nothing and
   * says nothing (and hides hints), so many frames don't hold the site's connections (over HTTP/1.1 a browser allows a host
   * six). An overlay that predates it ignores it, and the frame is live.
   */
  static?: boolean;
  /** A comparison frame (`compare=1`): its overlay compares and hides hints. */
  compare?: boolean;
}

/**
 * The preview link for a token, opening `path`: the template's `{token}` filled in and its `path` set; with
 * `adminOrigin`, `&admin=` in the fragment, and with `slot`, `&slot=` (the pane's link; a link for a new tab names
 * neither, so it never touches the pane's cookies). With `locale` (a site with a host per locale, whose paths name
 * none), `&locale=` beside the path, which the front end's preview route carries along. With `options.static`,
 * `&static=1` (M24).
 */
export function previewLink(
  template: string,
  token: string,
  path: string,
  adminOrigin: string | null,
  slot: string | null = null,
  locale: string | null = null,
  options: PreviewLinkOptions = {},
): string | null {
  let url: URL;
  try {
    url = new URL(template.replace("{token}", encodeURIComponent(token)));
  } catch {
    return null;
  }
  url.searchParams.set("path", path.startsWith("/") ? path : `/${path}`);
  if (locale !== null) url.searchParams.set("locale", locale);
  const extra = [
    ...(adminOrigin !== null ? [`admin=${encodeURIComponent(adminOrigin)}`] : []),
    ...(slot !== null ? [`slot=${slot}`] : []),
    ...(options.static === true ? ["static=1"] : []),
    ...(options.compare === true ? ["compare=1"] : []),
  ];
  if (extra.length > 0) {
    const hash = url.hash.replace(/^#/, "");
    url.hash = [...(hash.length > 0 ? [hash] : []), ...extra].join("&");
  }
  return url.toString();
}

/** Where the admin keeps its tab's preview slot (sessionStorage: per tab, kept across reloads). */
export const SLOT_STORAGE_KEY = "aronia:admin:previewSlot";

function randomSlot(): string {
  const bytes = new Uint8Array(12);
  crypto.getRandomValues(bytes);
  return Array.from(bytes, (b) => "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789"[b % 62]).join("");
}

/**
 * The tab's preview slot from its storage, or a new one stored there (a fresh slot when storage is blocked). Kept per tab
 * across reloads, so reloading the admin reuses its slot's cookies on the site instead of leaving them behind.
 */
export function tabSlot(storage: Pick<Storage, "getItem" | "setItem"> | null): string {
  try {
    const kept = storage?.getItem(SLOT_STORAGE_KEY) ?? null;
    if (kept !== null && /^[A-Za-z0-9]{8,32}$/.test(kept)) return kept;
  } catch {
    // Storage that throws: a slot for this page load.
  }
  const slot = randomSlot();
  try {
    storage?.setItem(SLOT_STORAGE_KEY, slot);
  } catch {
    // As above.
  }
  return slot;
}

/** The channel admin tabs of one browser claim their preview slots on. */
export const SLOT_CHANNEL = "aronia:admin:preview-slots";

/** How long a tab that just took a slot listens for another live tab answering that it holds it. */
export const SLOT_CLAIM_MS = 2000;

/**
 * How long a tab waits for an answer before its pane first loads a frame with its slot: a duplicated tab must not load
 * the site with the copied slot (and overwrite the original's cookies) before the original had a chance to answer.
 */
export const SLOT_SETTLE_MS = 150;

/** The page, as far as the slot claim watches it: a tab coming back into view claims its slot again. */
export interface SlotPage {
  readonly visibilityState: DocumentVisibilityState;
  addEventListener(type: "visibilitychange", listener: () => void): void;
}

/** A BroadcastChannel, as far as the slot claim uses it. */
export interface SlotChannel {
  postMessage(message: unknown): void;
  addEventListener(type: "message", listener: (event: MessageEvent) => void): void;
}

/**
 * This tab's preview slot (docs/spec/07-frontend.md#the-admin-preview-pane), so two admin tabs previewing different
 * layers on the same site each keep their own token in the site's cookies. It starts as the one in the tab's
 * sessionStorage, which Duplicate tab and `window.open` without `noopener` copy: so the tab asks the others on the
 * channel who has it ("aronia:slot?"), every tab answers for the slot it holds ("aronia:slot!"), and a tab that hears
 * its new slot is taken (within {@link SLOT_CLAIM_MS}) picks another, stores it and asks again. The pane loads its
 * first frame only once the claim settled ({@link TabSlot.settled}: no answer within {@link SLOT_SETTLE_MS}, or a fresh
 * slot), and re-renders when the slot changes. A tab coming back into view asks again: a frozen background tab answers
 * nobody, so the duplicate kept the slot, and the one that comes back moves on instead.
 */
export class TabSlot {
  private slot: string;
  private claiming = false;
  private isSettled: boolean;
  private readonly tab = randomSlot();
  private readonly listeners = new Set<() => void>();

  constructor(
    private readonly storage: Pick<Storage, "getItem" | "setItem"> | null,
    private readonly channel: SlotChannel | null,
    private readonly timers: { setTimeout: (callback: () => void, ms: number) => unknown } = globalThis,
    page: SlotPage | null = null,
  ) {
    this.slot = tabSlot(storage);
    this.isSettled = channel === null;
    if (channel === null) return;
    channel.addEventListener("message", (event) => this.receive(event.data));
    page?.addEventListener("visibilitychange", () => {
      if (page.visibilityState === "visible") this.claim();
    });
    this.claim();
  }

  get current(): string {
    return this.slot;
  }

  /** The slot once the first claim settled, else null (the pane holds its first frame load until then). */
  get settled(): string | null {
    return this.isSettled ? this.slot : null;
  }

  /** Calls `listener` when the slot changes; returns the unsubscribe. */
  subscribe = (listener: () => void): (() => void) => {
    this.listeners.add(listener);
    return () => void this.listeners.delete(listener);
  };

  private claim(): void {
    this.claiming = true;
    const slot = this.slot;
    if (!this.isSettled) {
      this.timers.setTimeout(() => {
        if (this.slot !== slot || this.isSettled) return;
        this.isSettled = true;
        this.notify();
      }, SLOT_SETTLE_MS);
    }
    this.timers.setTimeout(() => {
      if (this.slot === slot) this.claiming = false;
    }, SLOT_CLAIM_MS);
    this.channel?.postMessage({ type: "aronia:slot?", slot, tab: this.tab });
  }

  private notify(): void {
    for (const listener of this.listeners) listener();
  }

  private receive(data: unknown): void {
    if (typeof data !== "object" || data === null) return;
    const m = data as { type?: unknown; slot?: unknown; tab?: unknown };
    if (typeof m.slot !== "string" || typeof m.tab !== "string" || m.tab === this.tab || m.slot !== this.slot) return;
    if (m.type === "aronia:slot?") {
      this.channel?.postMessage({ type: "aronia:slot!", slot: this.slot, tab: this.tab });
    } else if (m.type === "aronia:slot!" && this.claiming) {
      // A fresh random slot is nobody's: settled at once.
      this.slot = randomSlot();
      this.isSettled = true;
      try {
        this.storage?.setItem(SLOT_STORAGE_KEY, this.slot);
      } catch {
        // Storage that throws: the new slot lasts for this page load.
      }
      this.claim();
      this.notify();
    }
  }
}

/** The tab's slot, claimed on {@link SLOT_CHANNEL} where the browser has BroadcastChannel. */
export const TAB_SLOT: TabSlot = new TabSlot(
  (() => {
    try {
      return typeof sessionStorage === "undefined" ? null : sessionStorage;
    } catch {
      return null;
    }
  })(),
  (() => {
    try {
      return typeof BroadcastChannel === "undefined" ? null : new BroadcastChannel(SLOT_CHANNEL);
    } catch {
      return null;
    }
  })(),
  globalThis,
  typeof document === "undefined" ? null : document,
);

/** An address's path on the site (`/en/about`), from a page's URL (a path, or a whole URL when the site has hosts). */
export function sitePath(url: string): string {
  if (url.startsWith("/")) return url;
  try {
    const parsed = new URL(url);
    return parsed.pathname + parsed.search;
  } catch {
    return `/${url}`;
  }
}

/** Whether two paths on the site name the same page (a trailing slash aside). */
export function samePath(a: string, b: string): boolean {
  const trim = (path: string) => (path.length > 1 && path.endsWith("/") ? path.slice(0, -1) : path);
  return trim(a) === trim(b);
}

/** The path a form path sits in (`sections[k:a].headline` → `sections[k:a]` → `sections`), or null at a top field. */
export function parentPath(path: string): string | null {
  const at = Math.max(path.lastIndexOf("."), path.lastIndexOf("["));
  return at > 0 ? path.slice(0, at) : null;
}

/** A region clicked in the preview: the entry, locale and path its `editable()` attribute names. */
export interface FocusRequest {
  entry: string;
  locale: string;
  path: string;
  /** Where the region is in the frame's own pixels (an overlay that opens fields, M23). */
  rect?: RegionRect | null;
  /** The person asked for the field itself: a double-click, Enter or Alt-click (M23). */
  open?: boolean;
  /** Where in the text they clicked; none from the keyboard and from an older overlay. */
  caret?: CaretPlace;
}

/** A region's place in the frame's own pixels (M23). */
export interface RegionRect {
  x: number;
  y: number;
  width: number;
  height: number;
}

/**
 * What the page says about the region of the field open over it (`aronia:region`, M23): where it is now (`rect`, null
 * while the page doesn't show it), or that the person clicked outside every region or pressed Escape there (`ended`).
 */
export interface RegionUpdate {
  entry: string;
  path: string;
  rect: RegionRect | null;
  ended: "away" | "escape" | null;
}

function readRect(value: unknown): RegionRect | null {
  if (typeof value !== "object" || value === null) return null;
  const { x, y, width, height } = value as { [K in keyof RegionRect]?: unknown };
  const number = (n: unknown): n is number => typeof n === "number" && Number.isFinite(n);
  return number(x) && number(y) && number(width) && number(height) ? { x, y, width, height } : null;
}

/**
 * A region's text edited in place on the page (`aronia:edit`): `start`, each `input`, then `commit` (carrying the final
 * value, M17-C2) or `cancel`.
 */
export interface PageEdit {
  entry: string;
  locale: string;
  path: string;
  value: string;
  phase: "start" | "input" | "commit" | "cancel";
}

const EDIT_PHASES: ReadonlySet<string> = new Set(["start", "input", "commit", "cancel"]);

/**
 * A place on a page, by a region (`compare`, M24): its address, which of the regions with that address it is in the
 * page's order (`occurrence`), a short fingerprint of its text (null for a region holding others, as a rich-text field's
 * whole region does), where the page's reference line is from its top (`offset`, signed CSS pixels) and its height.
 */
export interface ScrollAnchor {
  entry: string;
  path: string;
  occurrence: number;
  text: string | null;
  offset: number;
  height: number;
}

/** Where a page is (`aronia:scroll` from it, `aronia:scrollTo` to the other frame): anchors, nearest first, and how far down it is (0 to 1). */
export interface ScrollPosition {
  anchors: ScrollAnchor[];
  ratio: number;
}

/** A changed block (or table row) inside a field's region: the field path, a fingerprint of its text, and which match of that text it is (M24). */
export interface OutlineBlock {
  path: string;
  text: string;
  occurrence: number;
}

/**
 * What a frame outlines (`aronia:outline`, M24): the changed entry's regions (at `paths`, the changed ones; all of an
 * entry's without), and the changed blocks inside a rich-text field's region (with `current` the one being reviewed),
 * `solid` (after) or `dashed` (before), with a label per entry (by id). `currentPath` names a changed field or
 * component (`body[k:q]`) whose own regions are the current one when it has no block fingerprint. Blocks and the
 * current path go only to an overlay that names `blocks`.
 */
export interface OutlineSet {
  entries: {
    entry: string;
    paths?: string[];
    /** Paths whose rich-text changes are named by `blocks`/`componentPaths` when the overlay takes blocks. */
    coveredPaths?: string[];
    /** Changed components' own addresses (`body[k:q]`), sent only to an overlay that takes blocks. */
    componentPaths?: string[];
    blocks?: OutlineBlock[];
    current?: number;
    currentPath?: string;
  }[];
  style: "solid" | "dashed";
  labels: Record<string, string>;
}

/** How many anchors a position carries at most. */
const MAX_ANCHORS = 24;

/** How many changed blocks an outline entry carries at most (the overlay's cap, in `compare.ts`). */
export const MAX_OUTLINE_BLOCKS = 64;

function readAnchor(value: unknown): ScrollAnchor | null {
  if (typeof value !== "object" || value === null) return null;
  const { entry, path, occurrence, text, offset, height } = value as { [K in keyof ScrollAnchor]?: unknown };
  if (typeof entry !== "string" || typeof path !== "string" || entry.length === 0 || path.length === 0) return null;
  if (typeof occurrence !== "number" || !Number.isInteger(occurrence) || occurrence < 0) return null;
  if (typeof offset !== "number" || !Number.isFinite(offset)) return null;
  if (height !== undefined && (typeof height !== "number" || !Number.isFinite(height) || height < 0)) return null;
  if (text !== null && text !== undefined && typeof text !== "string") return null;
  return { entry, path, occurrence, text: typeof text === "string" && text.length > 0 ? text : null, offset, height: typeof height === "number" ? height : 0 };
}

function readPosition(anchors: unknown, ratio: unknown): ScrollPosition | null {
  if (!Array.isArray(anchors) || typeof ratio !== "number" || !Number.isFinite(ratio)) return null;
  const read = anchors.slice(0, MAX_ANCHORS).map(readAnchor);
  if (read.some((a) => a === null)) return null;
  return { anchors: read as ScrollAnchor[], ratio: Math.min(1, Math.max(0, ratio)) };
}

/** A message from the preview, read. */
export type PreviewMessage =
  | { kind: "ready"; path: string; features: string[] }
  | { kind: "focus"; focus: FocusRequest }
  | { kind: "edit"; edit: PageEdit }
  | { kind: "point"; on: boolean }
  | { kind: "region"; region: RegionUpdate }
  | { kind: "scroll"; scroll: ScrollPosition };

/**
 * Reads a message from the preview: `aronia:ready` (with the page's path and what the overlay does beyond focus and
 * highlight, its `features`), `aronia:focus`, `aronia:edit`, `aronia:point`, `aronia:region` or `aronia:scroll` (M24, the
 * person scrolled the page); null for anything else.
 */
export function readPreviewMessage(data: unknown): PreviewMessage | null {
  if (typeof data !== "object" || data === null) return null;
  const m = data as {
    type?: unknown;
    version?: unknown;
    entry?: unknown;
    locale?: unknown;
    path?: unknown;
    features?: unknown;
    value?: unknown;
    phase?: unknown;
    on?: unknown;
    rect?: unknown;
    caret?: unknown;
    open?: unknown;
    ended?: unknown;
    anchors?: unknown;
    ratio?: unknown;
  };
  if (m.version !== PROTOCOL_VERSION) return null;
  if (m.type === "aronia:scroll") {
    const scroll = readPosition(m.anchors, m.ratio);
    return scroll === null ? null : { kind: "scroll", scroll };
  }
  // The overlay ended pointing itself (Escape there): M22-A.
  if (m.type === "aronia:point" && typeof m.on === "boolean") return { kind: "point", on: m.on };
  if (m.type === "aronia:ready") {
    const features = Array.isArray(m.features) ? m.features.filter((f): f is string => typeof f === "string") : [];
    return { kind: "ready", path: typeof m.path === "string" && m.path.startsWith("/") ? m.path : "/", features };
  }
  if (m.type === "aronia:focus" && typeof m.entry === "string" && typeof m.locale === "string" && typeof m.path === "string" && m.entry.length > 0 && m.path.length > 0) {
    const caret = readCaretPlace(m.caret);
    return { kind: "focus", focus: { entry: m.entry, locale: m.locale, path: m.path, ...(m.rect !== undefined ? { rect: readRect(m.rect) } : {}), ...(m.open === true ? { open: true } : {}), ...(caret ? { caret } : {}) } };
  }
  if (m.type === "aronia:region" && typeof m.entry === "string" && typeof m.path === "string") {
    return { kind: "region", region: { entry: m.entry, path: m.path, rect: readRect(m.rect), ended: m.ended === "away" || m.ended === "escape" ? m.ended : null } };
  }
  if (
    m.type === "aronia:edit" &&
    typeof m.entry === "string" &&
    typeof m.locale === "string" &&
    typeof m.path === "string" &&
    typeof m.value === "string" &&
    typeof m.phase === "string" &&
    EDIT_PHASES.has(m.phase) &&
    m.entry.length > 0 &&
    m.path.length > 0
  ) {
    return { kind: "edit", edit: { entry: m.entry, locale: m.locale, path: m.path, value: m.value, phase: m.phase as PageEdit["phase"] } };
  }
  return null;
}

/** A field the open form takes edits for from the page: its path, label in the admin's language, and lines. */
export interface PageField {
  path: string;
  label: string;
  multiLine: boolean;
}

/** What the pane tells the page it may edit in place (`aronia:fields`): the open form's entry, locale and fields. */
export interface PageFields {
  entry: string;
  /** Null for an entry without variants (its fields read the same in every locale). */
  locale: string | null;
  editable: readonly PageField[];
  /** What the overlay announces as an edit starts and ends, `{label}` the field's label, and its hint beside a link
   * that holds a field (a plain click follows the link; Alt-click reaches the field). */
  messages: { start: string; startMultiLine: string; commit: string; cancel: string; linkHint: string; followHint?: string };
  /**
   * The admin opens fields over the page (M23), and is told where their regions are: `double`, where text is edited in
   * place on a double-click; `tap`, on a phone, where a tap opens its field and nothing is edited in place. An overlay that doesn't do it (`features`
   * without `open`) is sent the fields without this, and edits plain text in place on a phone as before.
   */
  open?: "double" | "tap";
}

/** What the pane asks the site to outline: a field of an entry, the whole entry, or nothing (`entry: null`). */
export interface Highlight {
  entry: string | null;
  path?: string;
}

/** A plain text field's value as the form shows it, for the page to follow (`previous`: what it showed before). */
export interface PagePatch {
  entry: string;
  /** Null for an entry without variants (its fields read the same in every locale). */
  locale: string | null;
  path: string;
  previous: string;
  value: string;
}

/**
 * The channel to the site in the pane's iframe: messages go to the origin of the preview route the frame was given only
 * (a page elsewhere in the frame never gets them; each frame its own, so one channel serves sites on different origins), and the last highlight goes again when the overlay says it is listening (after every load).
 * Patches go only to an overlay that said it takes them (`features` in its `aronia:ready`), at most once per animation
 * frame per field: a frame's keystrokes are one patch, from the value before the first to the value after the last.
 */
export class PreviewChannel {
  private frame: HTMLIFrameElement | null = null;
  private last: Highlight | null = null;
  private features: ReadonlySet<string> = new Set();
  private readonly pending = new Map<string, PagePatch>();
  private scheduled = false;
  /** The value each field's patches last gave the page, by field (so the page can be set back when the form goes back). */
  private readonly shown = new Map<string, string>();
  private fieldsSent: PageFields | null = null;
  private fieldsJson: string | null = null;
  private isPointing = false;
  private openedRef: Pick<FocusRequest, "entry" | "locale" | "path"> | null = null;
  private outlined: OutlineSet | null = null;
  private isBrowsing = false;

  /** The origin of the preview route the frame loads (its site's), which messages go to and come from. */
  private frameOrigin: string | null;

  /** `origin`: the frames' origin until a frame is attached with its own (a channel for one site). */
  constructor(
    origin: string | null = null,
    private readonly schedule: (callback: () => void) => unknown = (callback) => requestAnimationFrame(() => callback()),
  ) {
    this.frameOrigin = origin;
  }

  /** The origin of the site in the frame: messages go there only, and only its come in. */
  get origin(): string | null {
    return this.frameOrigin;
  }

  /** The iframe the site loads in, or null. */
  get element(): HTMLIFrameElement | null {
    return this.frame;
  }

  /**
   * The iframe the site loads in (null when it goes), at the origin of its site's preview route (`origin`; the channel's
   * until now when left out). A new frame's overlay says again what it does. Pointing outlives a frame that goes (a
   * Reload, a remount): the next frame's `ready` asks again, if its overlay points.
   */
  attach(frame: HTMLIFrameElement | null, origin?: string | null): void {
    if (frame !== this.frame || (origin !== undefined && origin !== this.frameOrigin)) this.features = new Set();
    this.frame = frame;
    if (origin !== undefined) this.frameOrigin = origin;
  }

  /** Whether the overlay in the frame said it does `feature` (`patch`, `stega`). */
  has(feature: string): boolean {
    return this.features.has(feature);
  }

  /** Whether a message came from the site in the pane (its window and origin). */
  owns(event: MessageEvent): boolean {
    const window = this.frame?.contentWindow ?? null;
    return window !== null && this.frameOrigin !== null && event.source === window && event.origin === this.frameOrigin;
  }

  /**
   * The overlay is listening (a page loaded) and does `features`: the last highlight goes again, and the fields the page
   * may edit. The page was rendered by the server, so what earlier patches showed is forgotten. Returns whether pointing
   * ended here (it was on, and the new page's overlay doesn't point).
   */
  ready(features: readonly string[] = []): boolean {
    this.features = new Set(features);
    this.shown.clear();
    this.fieldsJson = null;
    if (this.fieldsSent !== null) this.fields(this.fieldsSent);
    if (this.isBrowsing) this.browse(true);
    // The open field before the highlight, as when it opens: the page doesn't scroll to a region that shows.
    if (this.openedRef !== null) this.opened(this.openedRef);
    if (this.last !== null) this.post(this.highlightMessage(this.last));
    if (this.outlined !== null) this.outline(this.outlined);
    // A new page while pointing: it is asked again (an overlay that doesn't point ends it).
    if (!this.isPointing) return false;
    return !this.point(true);
  }

  /**
   * Pointing (M22-A, for the assistant): with `on`, the overlay outlines regions under the pointer and sends the next one
   * clicked (or chosen with Enter) as `aronia:focus`, without following a link or starting an edit; `off` ends it.
   * Returns whether the overlay in the frame points (`features` has `point`); without it nothing is sent and pointing is
   * off. While it is on, the next focus from the page is the region pointed at ({@link takePoint}).
   */
  point(on: boolean): boolean {
    const can = this.has("point");
    const was = this.isPointing;
    this.isPointing = on && can;
    if (can && (on || was)) this.post({ type: "aronia:point", version: PROTOCOL_VERSION, on });
    return can;
  }

  /**
   * Browsing: the page is the person's, as on the site, so the overlay outlines nothing under the pointer and a click on
   * a region is the page's own (`aronia:browse`); again after every load. Sent only to an overlay that names `browse`: an
   * older one goes on saying which region was clicked, and whoever browses leaves that unread.
   */
  browse(on: boolean): void {
    const was = this.isBrowsing;
    this.isBrowsing = on;
    if (this.has("browse") && (on || was)) this.post({ type: "aronia:browse", version: PROTOCOL_VERSION, on });
  }

  /** Whether the admin asked the overlay to point and it hasn't picked a region yet. */
  get pointing(): boolean {
    return this.isPointing;
  }

  /**
   * A focus came from the page: when pointing, it is the region pointed at, and pointing ends (the overlay ended it with
   * the click). Returns whether it was taken as such.
   */
  takePoint(): boolean {
    if (!this.isPointing) return false;
    this.isPointing = false;
    return true;
  }

  /** The overlay ended pointing itself (Escape there). */
  pointEnded(): void {
    this.isPointing = false;
  }

  /**
   * The fields the open form takes edits for from the page (`aronia:fields`, M17-C): sent to an overlay that edits
   * (`features` has `edit`) when they change, and again after every load. Null: none (no form, or nothing writable).
   */
  fields(fields: PageFields | null): void {
    this.fieldsSent = fields;
    if (!this.has("edit")) return;
    const open = fields?.open !== undefined && this.has("open") ? fields.open : undefined;
    const message =
      fields === null
        ? null
        : { type: "aronia:fields", version: PROTOCOL_VERSION, entry: fields.entry, locale: fields.locale, editable: open === "tap" ? [] : fields.editable, messages: fields.messages, ...(open ? { open } : {}) };
    const json = JSON.stringify(message);
    if (json === this.fieldsJson) return;
    this.fieldsJson = json;
    // No form: an empty list, so nothing on the page takes edits.
    this.post(message ?? { type: "aronia:fields", version: PROTOCOL_VERSION, entry: "-", locale: null, editable: [] });
  }

  /**
   * Whether an edit from the page is for the fields last sent: the same entry, the same locale (any for an entry without
   * variants) and one of the paths. The person's activation is the pane's to check.
   */
  allowsEdit(edit: PageEdit): boolean {
    const fields = this.fieldsSent;
    if (fields === null || !this.has("edit") || edit.entry !== fields.entry) return false;
    if (fields.locale !== null && edit.locale !== fields.locale) return false;
    if (fields.open === "tap" && this.has("open")) return false;
    return fields.editable.some((f) => f.path === edit.path);
  }

  /**
   * The form's value of a field after a change that wasn't the editor's own typing (a held change discarded, a
   * conflict's other side taken, a restore): when the page was patched to another value of it, it is patched back, so
   * it never keeps a value that wasn't saved. A field the page wasn't patched for is left to the server's render.
   */
  sync(patch: Omit<PagePatch, "previous">): void {
    const shown = this.shown.get(this.keyOf(patch));
    if (shown === undefined || shown === patch.value) return;
    this.patch({ ...patch, previous: shown });
  }

  private keyOf(patch: Pick<PagePatch, "entry" | "locale" | "path">): string {
    return `${patch.entry}\u0000${patch.locale ?? ""}\u0000${patch.path}`;
  }

  highlight(highlight: Highlight): void {
    this.last = highlight;
    this.post(this.highlightMessage(highlight));
  }

  /**
   * The region whose field is open over the page (`aronia:opened`, M23): the overlay says where it is as it moves, again
   * after every load. Null: none any more.
   */
  opened(ref: Pick<FocusRequest, "entry" | "locale" | "path"> | null): void {
    this.openedRef = ref;
    if (!this.has("open")) return;
    this.post({ type: "aronia:opened", version: PROTOCOL_VERSION, ref: ref === null ? null : { entry: ref.entry, locale: ref.locale, path: ref.path } });
  }

  /**
   * Outlines a changeset's changed regions in the frame (`aronia:outline`, M24), again after every load; an empty set
   * clears them. Sent only to an overlay that compares (`features` has `compare`), and it is that overlay's cue to say
   * where its page is when the person scrolls it (`aronia:scroll`). Null: outline nothing, and stop sending. Returns
   * whether the overlay compares: one that doesn't gets a highlight of the selected entry instead (the caller's).
   */
  outline(set: OutlineSet | null): boolean {
    this.outlined = set;
    if (!this.has("compare")) return false;
    const sent = set ?? { entries: [], style: "solid", labels: {} };
    const blocks = this.has("blocks");
    this.post({
      type: "aronia:outline",
      version: PROTOCOL_VERSION,
      entries: sent.entries.map((e) => {
        const out: { entry: string; paths?: string[]; blocks?: OutlineBlock[]; current?: number; currentPath?: string } = { entry: e.entry };
        if (e.paths !== undefined) {
          // An older overlay (no blocks) outlines the rich-text field whole; a blocks-aware one gets the changed
          // blocks/components instead (even a side with none, so its field isn't outlined on that side).
          const covered = new Set(blocks ? (e.coveredPaths ?? []) : []);
          out.paths = [...new Set([...e.paths.filter((p) => !covered.has(p)), ...(blocks ? (e.componentPaths ?? []) : [])])];
        }
        if (blocks && e.blocks !== undefined && e.blocks.length > 0) {
          const list = e.blocks.slice(0, MAX_OUTLINE_BLOCKS).map((b) => ({ ...b }));
          out.blocks = list;
          if (e.current !== undefined && e.current >= 0 && e.current < list.length) out.current = e.current;
        }
        if (blocks && e.currentPath !== undefined && e.currentPath.length > 0) out.currentPath = e.currentPath;
        return out;
      }),
      style: sent.style,
      labels: { ...sent.labels },
    });
    return true;
  }

  /**
   * Scrolls the frame to where the other frame is (`aronia:scrollTo`, M24): the overlay goes to the first anchor it finds,
   * else to the ratio, at once, and says nothing of a scroll it made. Returns whether it was sent (the overlay compares).
   */
  scrollTo(position: ScrollPosition): boolean {
    if (!this.has("compare")) return false;
    this.post({
      type: "aronia:scrollTo",
      version: PROTOCOL_VERSION,
      anchors: position.anchors.slice(0, MAX_ANCHORS).map((a) => ({ ...a })),
      ratio: Math.min(1, Math.max(0, position.ratio)),
    });
    return true;
  }

  /**
   * Brings an entry's first outlined region (else its first region) into view (`aronia:scrollTo` with `entry`, M24), or a
   * field's region (`path`) or a changed block inside it (`block`); a page without one stays where it is. Path and block
   * go only to an overlay that names `blocks`. Returns whether it was sent (the overlay compares).
   */
  reveal(entry: string, path?: string | null, block?: OutlineBlock | null): boolean {
    if (!this.has("compare")) return false;
    const blocks = this.has("blocks");
    this.post({
      type: "aronia:scrollTo",
      version: PROTOCOL_VERSION,
      anchors: [],
      ratio: 0,
      entry,
      ...(blocks && path !== undefined && path !== null && path.length > 0 ? { path } : {}),
      ...(blocks && block !== undefined && block !== null ? { block: { ...block } } : {}),
    });
    return true;
  }

  /** A plain text field changed as the editor typed: the page follows (on the next animation frame). */
  patch(patch: PagePatch): void {
    if (!this.has("patch")) return;
    const key = this.keyOf(patch);
    this.shown.set(key, patch.value);
    const waiting = this.pending.get(key);
    this.pending.set(key, waiting ? { ...waiting, value: patch.value } : patch);
    if (this.scheduled) return;
    this.scheduled = true;
    this.schedule(() => this.flushPatches());
  }

  private flushPatches(): void {
    this.scheduled = false;
    const patches = [...this.pending.values()];
    this.pending.clear();
    if (!this.has("patch")) return;
    for (const p of patches) {
      if (p.value !== p.previous) this.post({ type: "aronia:patch", version: PROTOCOL_VERSION, entry: p.entry, locale: p.locale, path: p.path, previous: p.previous, value: p.value });
    }
  }

  private highlightMessage(highlight: Highlight): object {
    return { type: "aronia:highlight", version: PROTOCOL_VERSION, entry: highlight.entry, ...(highlight.path !== undefined ? { path: highlight.path } : {}) };
  }

  private post(message: object): void {
    try {
      if (this.frameOrigin !== null) this.frame?.contentWindow?.postMessage(message, this.frameOrigin);
    } catch {
      // A frame between pages: the next ready sends it again.
    }
  }
}
