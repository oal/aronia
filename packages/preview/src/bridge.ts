// The browser half of preview (docs/spec/07-frontend.md#preview, #visual-editing): the SSE bridge that asks the
// framework to re-render when the stack's drafts change (server re-rendering, so no client-side data patching), the
// preview badge with the stack and expiry and an exit link, and the overlay that outlines editable regions. Inside the
// admin's preview pane (the origin the session names, which the link carried and the CMS confirmed), clicking one posts
// `aronia:focus` to the admin and `aronia:highlight` from the admin outlines a field's regions; standing alone,
// Alt-click copies the `aronia get` command for the field.

import { parseEditableRef } from "./editable.js";
import type { PreviewSession } from "./server.js";
import { claimPreviewSlot, installSlotTransport, reloadPreview, withoutSlotParam } from "./slot.js";

export interface BridgeOptions {
  /** The adapter's proxied stream. Default `/__aronia/preview/stream`. */
  streamUrl?: string;
  /** Asks the framework to re-render with the new drafts (`router.invalidate()`, `router.refresh()`, a reload). */
  refresh: () => void | Promise<void>;
  /** Called when the token expired (the stream says so). Default: reload (naming the frame's slot), which shows published content. */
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
 */
export function startPreviewBridge(options: BridgeOptions): () => void {
  const Source = options.EventSource ?? globalThis.EventSource;
  if (!Source) return () => {};
  const doc = options.document ?? (typeof document === "undefined" ? undefined : document);
  const slot = claimPreviewSlot(doc);
  const uninstall = installSlotTransport(doc);
  const base = options.streamUrl ?? "/__aronia/preview/stream";
  const source = new Source(slot !== null ? `${base}${base.includes("?") ? "&" : "?"}slot=${slot}` : base, { withCredentials: true });
  let timer: ReturnType<typeof setTimeout> | undefined;
  source.addEventListener("change", () => {
    clearTimeout(timer);
    timer = setTimeout(() => {
      void options.refresh();
    }, options.debounceMs ?? 150);
  });
  source.addEventListener("expired", () => {
    source.close();
    (options.onExpired ?? (() => reloadPreview(doc)))();
  });
  return () => {
    clearTimeout(timer);
    source.close();
    uninstall();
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

/** The preview protocol's version, on every message between the overlay and the admin (docs/spec/07-frontend.md#visual-editing). */
export const PREVIEW_PROTOCOL_VERSION = 1;

/** Preview to admin: a region was clicked; the admin focuses the field. */
export interface FocusMessage {
  type: "aronia:focus";
  version: number;
  entry: string;
  locale: string;
  path: string;
}

/** Preview to admin: the overlay is listening (after each load), on this page. */
export interface ReadyMessage {
  type: "aronia:ready";
  version: number;
  path: string;
}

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

// In a cascade layer, so any rule of the site's wins; the regions' look comes from custom properties a site sets
// (`--aronia-region-color`, `-width`, `-style`, `-offset`, `-fade-in`, `-fade-out`, `-delay`, `-group-strength`,
// `--aronia-highlight-fill`). Hover outlines the innermost region under the pointer only, not every region around it,
// after a short delay (passing over doesn't flash) and fading in and out; a region holding others (a list, an item) is
// outlined fainter. Transitions start a moment after mounting, so the outlines don't fade out on load.
const OVERLAY_STYLE = `@layer aronia{
html[data-aronia-overlay] [data-aronia]{cursor:pointer;outline:var(--aronia-region-width,2px) var(--aronia-region-style,solid) transparent;outline-offset:var(--aronia-region-offset,4px)}
html[data-aronia-overlay][data-aronia-settled] [data-aronia]{transition:outline-color var(--aronia-region-fade-out,.25s) ease-out}
html[data-aronia-overlay] [data-aronia]:is(:hover:not(:has([data-aronia]:hover)),:focus-visible){outline-color:var(--aronia-region-color,#2563eb);transition-duration:var(--aronia-region-fade-in,.12s);transition-delay:var(--aronia-region-delay,80ms)}
html[data-aronia-overlay] [data-aronia]:has([data-aronia]):hover:not(:has([data-aronia]:hover)){outline-color:color-mix(in srgb,var(--aronia-region-color,#2563eb) var(--aronia-region-group-strength,40%),transparent)}
@media (prefers-reduced-motion:reduce){html[data-aronia-overlay] [data-aronia]{transition:none!important}}
[data-aronia].aronia-highlight{outline:calc(var(--aronia-region-width,2px) + 1px) solid var(--aronia-region-color,#2563eb);outline-offset:var(--aronia-region-offset,4px);background-color:var(--aronia-highlight-fill,color-mix(in srgb,var(--aronia-region-color,#2563eb) 10%,transparent))}
#aronia-preview-badge{position:fixed;z-index:2147483647;right:12px;bottom:12px;display:flex;gap:.6em;align-items:center;
padding:.45em .8em;border-radius:999px;background:#111;color:#fff;font:13px/1.3 system-ui,sans-serif;box-shadow:0 2px 8px rgba(0,0,0,.3)}
#aronia-preview-badge a{color:#8ab4f8}
}`;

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
  // The frame's slot (the admin's pane): every request the page makes names it (the transport), so it reads its own
  // layer; the selector cookie, pointed at it on load and on every interaction, covers a load nothing could name.
  const slot = claimPreviewSlot(doc);
  const uninstall = installSlotTransport(doc);
  const claim = () => void claimPreviewSlot(doc);
  const style = doc.createElement("style");
  style.textContent = OVERLAY_STYLE;
  doc.head.appendChild(style);

  const badge = doc.createElement("div");
  badge.id = "aronia-preview-badge";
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
  doc.body.appendChild(badge);

  const inFrame = win.parent !== win;
  const adminOrigin = options.adminOrigin !== undefined ? options.adminOrigin : (options.session.adminOrigin ?? null);
  const linked = inFrame && typeof adminOrigin === "string" && adminOrigin.length > 0;
  // Regions show on hover only where clicking one does something: in the admin's pane, or standing alone while Alt is
  // held (Alt-click copies the command). A preview tab of its own looks like the site otherwise.
  const root = doc.documentElement;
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
  };
  const onBlur = () => {
    if (!linked) showRegions(false);
  };
  const onClick = (event: MouseEvent) => {
    const target = (event.target as Element | null)?.closest?.("[data-aronia]");
    const ref = parseEditableRef(target?.getAttribute("data-aronia"));
    if (!ref) return;
    if (linked) {
      // A disclosure (`<summary>`) still opens and closes; links and buttons don't act in the admin's pane.
      if (!(event.target as Element).closest?.("summary")) event.preventDefault();
      event.stopPropagation();
      const message: FocusMessage = { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, ...ref };
      win.parent.postMessage(message, adminOrigin);
    } else if (event.altKey) {
      // Outside the admin: the command a developer or an agent runs to edit the field.
      event.preventDefault();
      const command = `aronia get ${ref.entry} --locale ${ref.locale} --path ${ref.path}`;
      void win.navigator.clipboard?.writeText(command);
      label.textContent = `Copied: ${command}`;
    }
  };

  // The admin's last highlight, applied again when the page renders anew (a refresh replaces elements).
  let current: HighlightMessage | null = null;
  const apply = (scroll: boolean) => {
    for (const element of doc.querySelectorAll(".aronia-highlight")) element.classList.remove("aronia-highlight");
    if (current === null || current.entry === null) return;
    const regions: { element: Element; path: string }[] = [];
    for (const element of doc.querySelectorAll("[data-aronia]")) {
      const ref = parseEditableRef(element.getAttribute("data-aronia"));
      if (ref && ref.entry === current.entry) regions.push({ element, path: ref.path });
    }
    const field = current.path;
    let matched = field === undefined ? regions : regions.filter((r) => pathWithin(r.path, field));
    if (matched.length === 0 && field !== undefined) {
      // No region for the field itself: the closest region it is inside (a component's field in a region of its list).
      const around = regions.filter((r) => pathWithin(field, r.path));
      const longest = Math.max(0, ...around.map((r) => r.path.length));
      matched = around.filter((r) => r.path.length === longest);
    }
    for (const { element } of matched) element.classList.add("aronia-highlight");
    const first = matched[0]?.element as (Element & { scrollIntoView?: (o?: ScrollIntoViewOptions) => void }) | undefined;
    if (scroll && first?.scrollIntoView) first.scrollIntoView({ block: "nearest", behavior: "smooth" });
  };
  const onMessage = (event: MessageEvent) => {
    // Only the admin the session names, from the window this page is framed in.
    if (!linked || event.origin !== adminOrigin || event.source !== win.parent) return;
    const message = readHighlight(event.data);
    if (!message) return;
    current = message;
    apply(true);
  };
  let pending = false;
  const observer =
    linked && typeof win.MutationObserver === "function"
      ? new win.MutationObserver(() => {
          if (pending || current === null) return;
          pending = true;
          win.requestAnimationFrame(() => {
            pending = false;
            apply(false);
          });
        })
      : null;
  observer?.observe(doc.body, { childList: true, subtree: true });
  // `aronia:ready` after the page loads and after every navigation inside it that keeps the page (a client-side
  // router's), so the admin knows which page the frame shows; the exit link follows the page too.
  let posted: string | null = null;
  const onNavigated = () => {
    const path = withoutSlotParam(win.location.pathname + win.location.search);
    exit.href = exitHref();
    if (!linked || path === posted) return;
    posted = path;
    const ready: ReadyMessage = { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path };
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
  doc.addEventListener("click", onClick, true);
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
    doc.removeEventListener("click", onClick, true);
    win.removeEventListener("message", onMessage);
    doc.removeEventListener("keydown", onAlt, true);
    doc.removeEventListener("keyup", onAlt, true);
    win.removeEventListener("blur", onBlur);
    root.removeAttribute("data-aronia-overlay");
    win.cancelAnimationFrame(settle);
    root.removeAttribute("data-aronia-settled");
    for (const type of ["pointerdown", "keydown"] as const) doc.removeEventListener(type, claim, true);
    win.removeEventListener("focus", claim);
    win.removeEventListener("pageshow", claim);
    uninstall();
    badge.remove();
    style.remove();
  };
}
