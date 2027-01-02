// What the page on an entry's stage, the page at an address and the review's pages share (docs/spec/13-admin.md#preview): the
// preview token for a layer (made again before it expires), the frame's link (the tab's slot, the admin's origin, the
// page it shows kept across a renewal), the messages from the site in the frame (`aronia:ready`, `aronia:focus` after a
// person's gesture there, `aronia:edit` for the fields offered, and since M22-A the region pointed at), the pages the
// person goes to inside the frame, and the device widths drawn and scaled to fit. Holds no rule.
import { useQuery } from "@tanstack/react-query";
import { useCallback, useEffect, useRef, useState, useSyncExternalStore } from "react";
import { useApp, useUiLanguage } from "../../app.js";
import type { PreviewPlace } from "../../api.js";
import { PREVIEW_SUPPORT, supportKey } from "./support.js";
import { TAB_SLOT, previewLink, previewOrigin, readPreviewMessage, samePath, type CommentSelection, type DeviceWidth, type EditOffer, type FocusRequest, type PageEdit, type PageFields, type PreviewChannel, type RegionUpdate, type ScrollPosition } from "./link.js";

const DEVICE_KEY = "aronia:preview-device";

/** The device the person chose last in this browser (Desktop when nothing, or storage that throws). */
export function readDevice(): DeviceWidth {
  try {
    const stored = localStorage.getItem(DEVICE_KEY);
    return stored === "tablet" || stored === "phone" ? stored : "desktop";
  } catch {
    return "desktop";
  }
}

export function writeDevice(device: DeviceWidth): void {
  try {
    localStorage.setItem(DEVICE_KEY, device);
  } catch {
    // Without storage the choice lasts as long as the page.
  }
}

/** A token is made again this long before it expires, and never sooner than this after the last. */
const RENEW_BEFORE_MS = 45_000;
const RENEW_AT_LEAST_MS = 30_000;
const MAX_TIMER_MS = 2_147_483_647 - 60_000;

function renewIn(expiresAt: string | null | undefined): number | false {
  if (!expiresAt) return false;
  // A timer can't wait longer than about 24.8 days (a longer one fires at once).
  return Math.min(MAX_TIMER_MS, Math.max(RENEW_AT_LEAST_MS, Date.parse(expiresAt) - Date.now() - RENEW_BEFORE_MS));
}

/**
 * What a preview token reads: a layer (the shared drafts, or a changeset's stack) or, since M24, what is published now
 * (`published`, the review's Before of an open changeset), or a published changeset's version overlay, before or
 * after it (`before`, `after`; M24-B2).
 */
export type PreviewTokenKind = "layer" | "published" | "before" | "after";

/** The preview.createToken input for a kind of token, in the admin's shown language. */
export function tokenInput(site: string, changeset: string | null, kind: PreviewTokenKind, language: string) {
  if (kind === "published") return { site, published: true, language };
  if ((kind === "before" || kind === "after") && changeset) return { site, versions: { changeset, side: kind }, language };
  return changeset ? { site, changesets: [changeset], language } : { site, shared: true, language };
}

/**
 * The preview token for a site's layer (the shared drafts, or a changeset), for what is published now (`published`), or for
 * a published changeset's side (`before`, `after`), made again 45 seconds before it expires. Tokens are kept by kind, so two
 * frames of one site (the review's) each have their own.
 */
export function usePreviewToken(site: string, changeset: string | null, kind: PreviewTokenKind = "layer") {
  const { api } = useApp();
  const language = useUiLanguage();
  return useQuery({
    queryKey: ["preview-token", site, kind === "published" ? null : changeset, kind, language],
    queryFn: async () => {
      const created = await api.call("preview.createToken", tokenInput(site, changeset, kind, language));
      return { secret: created.secret, expiresAt: created.token.expiresAt };
    },
    retry: false,
    gcTime: 0,
    staleTime: (query) => {
      const ms = renewIn(query.state.data?.expiresAt);
      return ms === false ? Number.POSITIVE_INFINITY : ms;
    },
    refetchInterval: (query) => renewIn(query.state.data?.expiresAt),
    // Not while the admin's tab is in the background: renewed when it comes back (a stale token is fetched on focus).
    refetchIntervalInBackground: false,
  });
}

/**
 * How long a focus from the page waits when its field can be edited on the page: a double-click there edits the
 * field in place, and the form taking the focus meanwhile would end that edit (M17-C3; Windows' default time).
 */
export const DOUBLE_CLICK_MS = 500;

/**
 * Whether a message from the frame follows a person's click or key press there, so a script in the previewed site can't
 * move the form's focus by itself: the frame has the focus (a click or key press in it puts it there; a gesture
 * elsewhere in the admin takes it away), and the browser reports a user activation (a frame's reaches the page that
 * frames it) where it reports one.
 */
export function activated(frame: HTMLIFrameElement | null): boolean {
  if (frame === null || document.activeElement !== frame) return false;
  const activation = (navigator as Navigator & { userActivation?: { isActive: boolean } }).userActivation;
  return activation === undefined || activation.isActive;
}

/** The words of a selection, wherever on the screen they are. */
function wordsOf(selection: CommentSelection | null): string | null {
  if (selection === null) return null;
  const { rect: _, ...words } = selection;
  return JSON.stringify(words);
}

/** Whether the browser reports the person's activation now (a frame's reaches the page that frames it), where it reports one. */
export function pointGesture(): boolean {
  const activation = (navigator as Navigator & { userActivation?: { isActive: boolean } }).userActivation;
  return activation === undefined || activation.isActive;
}

export interface PreviewFrameOptions {
  channel: PreviewChannel;
  /** The preview route with `{token}` (Aronia:Admin:PreviewUrl). */
  template: string;
  site: string;
  /** The layer: a changeset, or null for the shared drafts. */
  changeset: string | null;
  /** The locale the link names, for a site with a host per locale (its paths name none); else null. */
  linkLocale: string | null;
  /** The page to open; null while it isn't known or there is none. */
  start: string | null;
  /** A region was clicked in the frame (after a person's gesture there). */
  onFocus: (focus: FocusRequest) => void;
  /** The person went to another page inside the frame: its entry in the token's stack. Never for the frame's own loads. */
  onFollow?: (place: PreviewPlace) => void;
  /** The person went to a page inside the frame that is no entry's, or that couldn't be looked up. */
  onNowhere?: (path: string) => void;
  /** Every page the frame says it shows (`aronia:ready`): `own` for the first after the frame's own load. */
  onShowing?: (path: string, own: boolean) => void;
  /** The fields the page may edit in place (`aronia:fields`), or null for none. */
  fields?: PageFields | null;
  /** A region's text edited in place, for one of `fields` (the channel checked); `active` after a person's gesture there. */
  onEdit?: (edit: PageEdit, active: boolean) => void;
  /** The frame's page loaded again, or the frame went away: an edit open on the page ends there. */
  onPageLoad?: () => void;
  /** The region pointed at while pointing (`channel.point(true)`), or null when the overlay ended pointing itself. */
  onPoint?: (focus: FocusRequest | null) => void;
  /** Where the open field's region is (`channel.opened`), or how the person left it on the page (M23). */
  onRegion?: (region: RegionUpdate) => void;
  /** Text double-clicked while browsing, which may be offered for editing; null when that goes. */
  onOffer?: (offer: EditOffer | null) => void;
  /** The frame reads what is published now (a published-only token, the review's Before; M24) rather than `changeset`'s layer. */
  published?: boolean;
  /**
   * The frame reads `changeset`'s version overlay, before or after it (a published changeset's side, M24-B2). A token the Query API
   * calls outdated (built for a model no longer applied) is made again once, unasked; `outdated` says if that one is too.
   */
  versions?: "before" | "after" | null;
  /**
   * Letters after the tab's slot (`a`, `b`): a frame of its own beside another of the same site in this tab, on a slot of its
   * own (the review's two; M24). The stage uses the tab's slot itself.
   */
  slotSuffix?: string;
  /** The person scrolled the page (`aronia:scroll`, from an overlay that compares; M24): where it is now. */
  onScroll?: (position: ScrollPosition) => void;
  /** The frame is one side of a comparison (`compare=1`): its overlay hides hints. */
  compare?: boolean;
}

/**
 * The frame's state and wiring: the token, the link (`src`), the page it shows, whether its overlay is listening, the
 * ref the iframe takes, Reload and the link for a new tab. A new token keeps the page the frame shows; a new `start`
 * the frame already shows (the person went there, and the caller followed) keeps the frame as it is.
 */
export function usePreviewFrame({ channel, template, site, changeset, linkLocale, start, onFocus, onFollow, onNowhere, onShowing, fields = null, onEdit, onPageLoad, onPoint, onRegion, onOffer, published = false, versions = null, slotSuffix = "", onScroll, compare = false }: PreviewFrameOptions) {
  const { resolvePreview, checkPreview } = useApp();
  const token = usePreviewToken(site, changeset, versions ?? (published ? "published" : "layer"));
  const [showing, setShowing] = useState<string | null>(null);
  const [reloads, setReloads] = useState(0);
  const [ready, setReady] = useState(false);
  // A new token keeps the page the frame shows; the start page otherwise. A start the frame shows already
  // keeps the frame as it is: the same link, so nothing loads again.
  const linkPath = useRef<string | null>(null);
  const opened = useRef<{ secret: string | null; reloads: number; start: string | null }>({ secret: null, reloads: -1, start: null });
  // Back to the page the link names already, from one the person walked to in the frame: the same link, loaded again.
  const returns = useRef(0);
  const homing = useRef(false);
  // Another page was asked for and hasn't said it shows: `showing` is the page before it, which a new token never goes back to.
  const leaving = useRef(false);
  const secret = token.data?.secret ?? null;
  // A version overlay's page that hasn't said it shows a few seconds after its link loaded: its token is asked about (below).
  const [probe, setProbe] = useState(0);
  const outdated = useOutdated(versions !== null, site, secret, probe, checkPreview, token.refetch);
  if (secret !== opened.current.secret || reloads !== opened.current.reloads || start !== opened.current.start) {
    const fresh = start !== opened.current.start;
    const sameFrame = secret === opened.current.secret && reloads === opened.current.reloads;
    // Where the frame is: the page it shows, or while a link loads, that link's (the page before it is on its way out).
    const at = ready ? showing : linkPath.current;
    const keep = fresh && sameFrame && showing !== null && at !== null && linkPath.current !== null && start !== null && samePath(start, at);
    if (!keep) {
      const before = linkPath.current;
      linkPath.current = fresh || showing === null || homing.current || leaving.current ? start : showing;
      if (fresh) leaving.current = true;
      if (fresh && sameFrame && showing !== null && before !== null && before === linkPath.current) returns.current++;
    }
    homing.current = false;
    opened.current = { secret, reloads, start };
  }
  // What the iframe is keyed by: each change of it loads the link anew.
  const nonce = reloads + returns.current;
  // The tab's slot: another admin tab holding it (a duplicated tab) makes this one take a new one. Null until its
  // claim settled, so the first frame never loads with a slot a duplicated tab copied from a live one.
  const tabSlot = useSyncExternalStore(TAB_SLOT.subscribe, () => TAB_SLOT.settled);
  const slot = tabSlot === null ? null : `${tabSlot}${slotSuffix}`;
  const src = secret && linkPath.current && slot !== null ? previewLink(template, secret, linkPath.current, window.location.origin, slot, linkLocale, compare ? { compare: true } : {}) : null;

  const onFocusRef = useRef(onFocus);
  onFocusRef.current = onFocus;
  const onFollowRef = useRef(onFollow);
  onFollowRef.current = onFollow;
  const onNowhereRef = useRef(onNowhere);
  onNowhereRef.current = onNowhere;
  const onShowingRef = useRef(onShowing);
  onShowingRef.current = onShowing;
  const onEditRef = useRef(onEdit);
  onEditRef.current = onEdit;
  const onPageLoadRef = useRef(onPageLoad);
  onPageLoadRef.current = onPageLoad;
  const onPointRef = useRef(onPoint);
  onPointRef.current = onPoint;
  const onOfferRef = useRef(onOffer);
  onOfferRef.current = onOffer;
  const onRegionRef = useRef(onRegion);
  onRegionRef.current = onRegion;
  const onScrollRef = useRef(onScroll);
  onScrollRef.current = onScroll;

  // A new link loads a new page: linked again once its overlay says it is listening. The first `ready` after it is the
  // frame's own load (wherever the site took it), never a page to follow.
  const ownLoad = useRef(true);
  useEffect(() => {
    ownLoad.current = true;
    setReady(false);
    onPageLoadRef.current?.();
  }, [src, nonce]);
  useEffect(() => {
    if (versions === null || src === null || ready) return;
    const timer = window.setTimeout(() => setProbe((n) => n + 1), OUTDATED_PROBE_MS);
    return () => window.clearTimeout(timer);
  }, [versions, src, nonce, ready]);

  // The fields the page may edit: sent when they change (the channel sends only what changed, and again after a load).
  useEffect(() => channel.fields(fields), [channel, fields]);
  const where = useRef({ site, secret, linkLocale, template });
  where.current = { site, secret, linkLocale, template };
  const showingRef = useRef<string | null>(null);
  const follows = useRef(0);
  useEffect(() => {
    // A page the person went to inside the frame: its entry in the token's stack, the latest navigation's only.
    const follow = (path: string) => {
      const { site: on, secret: bearer, linkLocale: inLocale } = where.current;
      const asked = ++follows.current;
      if (bearer === null || onFollowRef.current === undefined) return;
      void resolvePreview(on, path, bearer, inLocale).then((place) => {
        if (asked !== follows.current) return;
        if (place !== null) onFollowRef.current?.(place);
        else onNowhereRef.current?.(path);
      });
    };
    /** The words last said to be selected. */
    let selected: string | null = null;
    // A focus waiting out the double-click time (for a field the page can edit).
    let focusLater: number | undefined;
    const onMessage = (event: MessageEvent) => {
      if (!channel.owns(event)) return;
      const message = readPreviewMessage(event.data);
      if (message?.kind === "ready") {
        const own = ownLoad.current;
        ownLoad.current = false;
        const before = showingRef.current;
        showingRef.current = message.path;
        leaving.current = false;
        setShowing(message.path);
        setReady(true);
        // Whether the site's overlay keeps two frames of a tab apart: the review loads a second
        // frame of the site only once one said so.
        PREVIEW_SUPPORT.set(supportKey(where.current.template, where.current.site), message.features.includes("compare") ? "compares" : "older");
        // Pointing that the new page's overlay can't take ends there, and the pointer hears it.
        if (channel.ready(message.features)) onPointRef.current?.(null);
        onPageLoadRef.current?.();
        onOfferRef.current?.(null);
        onShowingRef.current?.(message.path, own);
        if (!own && before !== null && !samePath(before, message.path)) follow(message.path);
      } else if (message?.kind === "scroll") {
        // The overlay says it only after the person's own gesture in its frame, so two frames never echo each other.
        onScrollRef.current?.(message.scroll);
      } else if (message?.kind === "region") {
        // Only where something is, and how the person left it: at most a field open over the page closes, its changes kept.
        onRegionRef.current?.(message.region);
      } else if (message?.kind === "offer") {
        // Text double-clicked while browsing: a button is offered at most, and never by a script in the site alone.
        if (message.offer === null || activated(channel.element)) onOfferRef.current?.(message.offer);
      } else if (message?.kind === "marks") {
        channel.say(message);
      } else if (message?.kind === "selection") {
        // A button is offered at most, and only while the person is in the frame; writing starts after their key or press there.
        // The same words again are only somewhere else (the page scrolled): heard wherever the focus is, so the button goes along.
        const words = wordsOf(message.selection);
        const heard = message.selection === null && !message.write ? true : message.write ? activated(channel.element) : document.activeElement === channel.element || words === selected;
        if (!heard) return;
        selected = words;
        channel.say(message);
      } else if (message?.kind === "chosen") {
        if (activated(channel.element)) channel.say(message);
      } else if (message?.kind === "point") {
        if (!message.on && channel.pointing) {
          channel.pointEnded();
          onPointRef.current?.(null);
        }
      } else if (message?.kind === "focus" && channel.pointing && pointGesture()) {
        // The region pointed at (M22-A): the pointing's, not a field to open. The overlay keeps the press before the click
        // from the page while pointing (M22-A), which keeps the focus out of the frame too, so only an activation is
        // asked for here. That is no safeguard (the press on Point is one): the region only becomes a chip the person
        // sees and sends or removes, and the host reads its value as the person (M22-C).
        window.clearTimeout(focusLater);
        channel.takePoint();
        onPointRef.current?.(message.focus);
      } else if (message?.kind === "focus" && activated(channel.element)) {
        window.clearTimeout(focusLater);
        const focus = message.focus;
        // The field itself was asked for (its double-click or key press): at once, whatever its first click waited for.
        // Otherwise a field the page can edit in place (the overlay edits, and the field was offered to it).
        if (!focus.open && channel.allowsEdit({ ...focus, value: "", phase: "start" })) focusLater = window.setTimeout(() => onFocusRef.current(focus), DOUBLE_CLICK_MS);
        else onFocusRef.current(focus);
      } else if (message?.kind === "edit" && channel.allowsEdit(message.edit)) {
        // A double-click started an edit in place: its first click's focus is dropped.
        if (message.edit.phase === "start") window.clearTimeout(focusLater);
        onEditRef.current?.(message.edit, activated(channel.element));
      }
    };
    window.addEventListener("message", onMessage);
    return () => {
      window.clearTimeout(focusLater);
      window.removeEventListener("message", onMessage);
    };
  }, [channel, resolvePreview]);

  // The frame's site's origin: the channel compares messages with it (one channel may show sites on other origins).
  const frameOrigin = previewOrigin(template);
  const frameRef = useCallback(
    (frame: HTMLIFrameElement | null) => {
      channel.attach(frame, frame === null ? undefined : frameOrigin);
      // A new frame element loads its page anew; one going away takes its page with it.
      if (frame !== null) ownLoad.current = true;
      onPageLoadRef.current?.();
    },
    [channel, frameOrigin],
  );

  /** The page the frame shows, else the one it was opened at. */
  const current = showing ?? linkPath.current;
  const openInTab = () => {
    if (!secret) return;
    const link = previewLink(template, secret, current ?? "/", null, null, linkLocale);
    if (link) window.open(link, "_blank", "noopener,noreferrer");
  };
  const reload = () => setReloads((n) => n + 1);
  /** Back to the page the frame was opened at, from wherever the person went in it. */
  const home = useCallback(() => {
    homing.current = true;
    follows.current++;
    setReloads((n) => n + 1);
  }, []);
  return { token, secret, src, showing, current, ready, nonce, reload, home, openInTab, frameRef, outdated };
}

/** How long a version overlay's frame may load without saying it shows before its token is asked about (M24-B2). */
export const OUTDATED_PROBE_MS = 3_000;

/**
 * A version overlay's token, asked about when its page doesn't show (`probe` counts the times; M24-B2): one the Query API calls
 * outdated (built for a model no longer applied) is made again at once, unasked, and only if the new one is outdated too does
 * the frame say so (true). Every other token is never asked about (false).
 */
function useOutdated(versions: boolean, site: string, secret: string | null, probe: number, check: (site: string, token: string) => Promise<"ok" | "outdated">, renew: () => unknown): boolean {
  const [outdated, setOutdated] = useState<{ secret: string; again: boolean } | null>(null);
  const renewRef = useRef(renew);
  renewRef.current = renew;
  // How many outdated tokens in a row: the first is renewed, the second shown.
  const streak = useRef(0);
  useEffect(() => {
    if (!versions || secret === null || probe === 0) return;
    let live = true;
    void check(site, secret).then((state) => {
      if (!live) return;
      if (state === "ok") {
        streak.current = 0;
        setOutdated(null);
        return;
      }
      streak.current += 1;
      setOutdated({ secret, again: streak.current > 1 });
      if (streak.current === 1) void renewRef.current();
    });
    return () => {
      live = false;
    };
  }, [versions, site, secret, probe, check]);
  return outdated !== null && outdated.secret === secret && outdated.again;
}

/**
 * The site drawn at a device's width and scaled down to fit the stage's width, as tall as the stage (set through the
 * DOM: the page's CSP allows no style attribute). The box around the frame takes the scaled size, so the focus ring it
 * draws lines up. `width` null: the stage's own width, unscaled (a phone's); with `fill`, the stage's own width
 * where that is `width` or more. Measured again when
 * `layoutKey` changes (the frame's link: the stage is drawn anew).
 */
export function useDeviceFit(width: number | null, layoutKey: string | null, fill = false) {
  const stage = useRef<HTMLDivElement>(null);
  const box = useRef<HTMLDivElement>(null);
  const sizer = useRef<HTMLDivElement>(null);
  const [shown, setShown] = useState<{ width: number; percent: number } | null>(null);
  useEffect(() => {
    const outer = stage.current;
    const frameBox = box.current;
    const inner = sizer.current;
    if (!outer || !frameBox || !inner) return;
    const fit = () => {
      const style = getComputedStyle(outer);
      const availWidth = outer.clientWidth - (parseFloat(style.paddingLeft) || 0) - (parseFloat(style.paddingRight) || 0);
      const availHeight = outer.clientHeight - (parseFloat(style.paddingTop) || 0) - (parseFloat(style.paddingBottom) || 0);
      // Hidden (a closed sheet) or not laid out yet: measured again when it shows.
      if (availWidth <= 0 || availHeight <= 0) return;
      const drawn = width === null || (fill && availWidth >= width) ? Math.floor(availWidth) : width;
      const scale = Math.min(1, availWidth / drawn);
      frameBox.style.setProperty("--preview-box-width", `${Math.floor(drawn * scale)}px`);
      frameBox.style.setProperty("--preview-box-height", `${Math.floor(availHeight)}px`);
      inner.style.setProperty("--preview-scale", String(scale));
      inner.style.setProperty("--preview-width", `${drawn}px`);
      inner.style.setProperty("--preview-height", `${Math.ceil(availHeight / scale)}px`);
      const percent = Math.round(scale * 100);
      setShown((before) => (before?.width === drawn && before.percent === percent ? before : { width: drawn, percent }));
    };
    fit();
    if (typeof ResizeObserver !== "function") return;
    const observer = new ResizeObserver(fit);
    observer.observe(outer);
    return () => observer.disconnect();
    // `layoutKey`: what lays the stage out anew (the frame's link).
  }, [width, layoutKey, fill]);
  return { stage, box, sizer, shown };
}
