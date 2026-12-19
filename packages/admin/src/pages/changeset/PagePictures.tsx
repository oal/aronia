// Small pictures of an entry's first page before and after a changeset, on the changeset's page (M24-C,
// docs/spec/13-admin.md#comparing-on-the-pages-m24): two frames loaded static (`static=1`: no stream, no overlay; 07's
// "Pictures of pages"), drawn at the compare route's desktop width and scaled down, the whole pair a link to the compare
// route at the entry. They load only while on screen, and at most `PICTURES_LIVE` pairs at once (`PictureBudget`): over
// HTTP/1.1 a browser allows a host six connections, shared by every admin tab. Until a frame of the site said its overlay
// keeps frames apart (`compare` in its `aronia:ready`; a static frame says so once), only one frame of the site loads: an
// older overlay keeps one slot state per tab, so two frames would read one slot. For an older one the pictures give way to
// a note (`PicturesNote`). An entry without a page on either side, or a page that can't be previewed, shows nothing.
// Holds no rule: the addresses and what each token reads are the core's.
import { useQuery } from "@tanstack/react-query";
import { Link } from "@tanstack/react-router";
import { createContext, useContext, useEffect, useMemo, useRef, useState, useSyncExternalStore } from "react";
import { useApp, usePreviewTemplates, useSite } from "../../app.js";
import { useI18n } from "../../i18n/i18n.js";
import { entryPlaces } from "../../editor/preview/changesetPage.js";
import { usePreviewToken, type PreviewTokenKind } from "../../editor/preview/frame.js";
import { TAB_SLOT, previewLink, previewOrigin, readPreviewMessage } from "../../editor/preview/link.js";
import { PREVIEW_SUPPORT, supportKey, usePreviewSupport } from "../../editor/preview/support.js";
import { Icon } from "../../components/icons.js";
import { Notice } from "../../components/ui.js";

/** How many pairs of pictures are live at once (the rest wait as placeholders until they are scrolled to). */
export const PICTURES_LIVE = 3;

/**
 * Which pairs of pictures may load: those on screen, the first `limit` of them in the page's order. A pair that leaves the
 * screen gives its place up (its frames go, and come back from the browser's cache when it returns).
 */
export class PictureBudget {
  private readonly shown = new Map<string, Element>();
  private readonly listeners = new Set<() => void>();
  private readonly keys = new Map<string, string>();
  private current: ReadonlySet<string> = new Set();

  constructor(readonly limit: number = PICTURES_LIVE) {}

  /** The pairs that may load now. */
  get live(): ReadonlySet<string> {
    return this.current;
  }

  /** The sites (as `supportKey`s) the pairs show pages of. */
  get sites(): ReadonlySet<string> {
    return new Set(this.keys.values());
  }

  /** The pair that finds out whether a site's overlay keeps frames apart: the first that may load of those on it. */
  probe(key: string): string | null {
    for (const id of this.current) if (this.keys.get(id) === key) return id;
    return null;
  }

  /** A pair shows pages of a site (`key`), or no longer does (null). */
  site(id: string, key: string | null): void {
    if ((this.keys.get(id) ?? null) === key) return;
    if (key === null) this.keys.delete(id);
    else this.keys.set(id, key);
    this.notify();
  }

  private notify(): void {
    for (const listener of this.listeners) listener();
  }

  readonly subscribe = (listener: () => void): (() => void) => {
    this.listeners.add(listener);
    return () => void this.listeners.delete(listener);
  };

  /** A pair came on screen (`element`) or left it (null). */
  set(id: string, element: Element | null): void {
    if (element === null) this.shown.delete(id);
    else this.shown.set(id, element);
    const ordered = [...this.shown.entries()].sort(([, a], [, b]) => (a === b ? 0 : a.compareDocumentPosition(b) & Node.DOCUMENT_POSITION_FOLLOWING ? -1 : 1));
    const next = new Set(ordered.slice(0, this.limit).map(([key]) => key));
    if (next.size === this.current.size && [...ordered.slice(0, this.limit)].every(([key], i) => [...this.current][i] === key)) return;
    this.current = next;
    this.notify();
  }
}

const Budget = createContext<PictureBudget | null>(null);

/** The changeset page's pictures share one budget. */
export function PictureBudgetProvider({ children, limit = PICTURES_LIVE }: { children: React.ReactNode; limit?: number }) {
  const budget = useMemo(() => new PictureBudget(limit), [limit]);
  return <Budget.Provider value={budget}>{children}</Budget.Provider>;
}

/** The pairs' sites, read again whenever a pair names one. */
function useSites(budget: PictureBudget | null): string {
  return useSyncExternalStore(budget?.subscribe ?? noSubscribe, () => (budget === null ? "" : [...budget.sites].sort().join("\t")));
}

/**
 * In place of the pictures, once a site's overlay said it is older (it keeps one slot state per tab, so pictures side by
 * side would read one slot): a note that the site's preview package should be updated. Inside the budget's provider.
 */
export function PicturesNote() {
  const { t } = useI18n();
  const budget = useContext(Budget);
  const sites = useSites(budget);
  const older = useSyncExternalStore(PREVIEW_SUPPORT.subscribe, () => sites.length > 0 && sites.split("\t").some((key) => PREVIEW_SUPPORT.get(key) === "older"));
  if (!older) return null;
  return (
    <Notice tone="info" testId="pictures-older">
      <p>{t("pictures.older")}</p>
    </Notice>
  );
}

/** Whether this pair may load: it is on screen and among the first of those that are. */
function useLive(id: string, element: Element | null): boolean {
  const budget = useContext(Budget);
  // The element as it is mounted (a callback ref's): a pair drawn only once the sites are read is observed then.
  useEffect(() => {
    const at = element;
    if (budget === null || at === null || typeof IntersectionObserver !== "function") return;
    const observer = new IntersectionObserver((seen) => {
      for (const entry of seen) budget.set(id, entry.isIntersecting ? at : null);
    });
    observer.observe(at);
    return () => {
      observer.disconnect();
      budget.set(id, null);
    };
  }, [budget, id, element]);
  const live = useSyncExternalStore(budget?.subscribe ?? noSubscribe, () => budget?.live.has(id) ?? false);
  return live;
}

const noSubscribe = () => () => {};

/** Whether this pair is the one that finds out about its site's overlay (see `PictureBudget.probe`). */
function useProbe(id: string, key: string | null): boolean {
  const budget = useContext(Budget);
  useEffect(() => {
    if (budget === null) return;
    budget.site(id, key);
    return () => budget.site(id, null);
  }, [budget, id, key]);
  return useSyncExternalStore(budget?.subscribe ?? noSubscribe, () => (budget === null || key === null ? true : budget.probe(key) === id));
}

/** Where an entry's first page is, before and after (null on a side without it). */
export interface PicturePlace {
  site: string;
  locale: string | null;
  before: string | null;
  after: string | null;
}

export interface PagePicturesProps {
  changeset: string;
  entry: string;
  title: string;
  /** The changeset is published: each side reads its version overlay. */
  published: boolean;
  /** A published changeset's entry's place (changesets.compare has it); null when it has none. */
  place?: PicturePlace | null;
  /** An open changeset's entry: read its place once the pair is on screen (`entryPlaces`). */
  created?: boolean;
  takenDown?: boolean;
  /**
   * For an entry without a page of its own (an author, an image): a published page that shows it (changesets.compare's
   * `shownOn`), pictured at the same address on both sides, labelled with that page's title.
   */
  shownOn?: ShownOn | null;
}

/** A published page that shows an entry without one of its own, as changesets.compare names it. */
export interface ShownOn {
  entry: string;
  title: string | null;
  site: string;
  locale: string;
  path: string;
}

/**
 * The pair: Before and After pictures of the entry's first page, a link to the compare route at the entry. Nothing when the
 * site has no preview route or the person can't make preview tokens (the caller checks), or the entry has no page and
 * nothing names one that shows it.
 */
export function PagePictures({ changeset, entry, title, published, place, created = false, takenDown = false, shownOn = null }: PagePicturesProps) {
  const { t } = useI18n();
  const { api } = useApp();
  const { sites } = useSite();
  const templateOf = usePreviewTemplates();
  const [box, setBox] = useState<HTMLDivElement | null>(null);
  const live = useLive(entry, box);
  const read = useQuery({
    queryKey: ["compare-places", changeset, entry, null, takenDown],
    enabled: place === undefined && live,
    retry: false,
    staleTime: 60_000,
    queryFn: () => entryPlaces(api, changeset, entry, null, takenDown, created),
  });
  const own = place !== undefined ? place : (read.data ?? null);
  // Known to have no page of its own on either side: the page that shows it, if there is one.
  const pageless = (place !== undefined || read.isSuccess) && (own === null || (own.before === null && own.after === null));
  const shown = pageless && shownOn !== null ? shownOn : null;
  const at: PicturePlace | null = shown !== null ? { site: shown.site, locale: shown.locale, before: shown.path, after: shown.path } : own;
  // The page's site's preview address (sites.list; a host per locale: the locale's): a site without one here has no pictures.
  const template = at === null ? null : templateOf(at.site, sites.find((s) => s.id === at.site)?.urlStrategy === "hostPerLocale" ? at.locale : null);
  const key = at !== null && template !== null ? supportKey(template, at.site) : null;
  const support = usePreviewSupport(key);
  const probe = useProbe(entry, key);
  // Known to have no page on either side: nothing at all. A site whose overlay is older: the note says why there are none.
  if (pageless && shown === null) return null;
  if (at !== null && template === null) return null;
  if (support === "older") return null;
  // Until the site's overlay said it keeps frames apart, only the probe's first side with a page loads.
  const probing = support === undefined;
  const firstSide = at?.before !== null ? "before" : "after";
  const loads = (side: "before" | "after") => live && (!probing || (probe && side === firstSide));
  const sides = published ? { before: t("compare.published.before"), after: t("compare.published.after") } : { before: t("compare.before"), after: t("compare.after") };
  return (
    <div className="page-pictures" ref={setBox} data-testid="page-pictures" data-live={live ? "true" : undefined}>
      {shown !== null ? (
        <p className="page-pictures-shown muted" data-testid="pictures-shown-on">
          {t("pictures.shownOn", { title: shown.title ?? t("entry.untitled") })}
        </p>
      ) : null}
      <Link to="/changesets/$id/compare" params={{ id: changeset }} search={{ entry }} className="page-pictures-link">
        <span className="visually-hidden">{t("pictures.open", { title, path: at?.after ?? at?.before ?? "/" })}</span>
        <Picture side="before" label={sides.before} live={loads("before")} place={at} changeset={changeset} kind={published ? "before" : "published"} empty={created ? t("pictures.new") : t("pictures.none")} />
        <Icon name="chevronRight" />
        <Picture side="after" label={sides.after} live={loads("after")} place={at} changeset={changeset} kind={published ? "after" : "layer"} empty={takenDown ? t("pictures.down") : t("pictures.none")} />
      </Link>
    </div>
  );
}

function Picture({ side, label, live, place, changeset, kind, empty }: { side: "before" | "after"; label: string; live: boolean; place: PicturePlace | null; changeset: string; kind: PreviewTokenKind; empty: string }) {
  const path = place === null ? undefined : side === "before" ? place.before : place.after;
  return (
    <span className={`page-picture page-picture-${side}`} data-side={side}>
      <span className="page-picture-label">{label}</span>
      {path === null ? (
        <span className="page-picture-empty">{empty}</span>
      ) : live && place !== null && path !== undefined ? (
        <PictureFrame site={place.site} locale={place.locale} path={path} changeset={changeset} kind={kind} side={side} label={label} />
      ) : (
        <span className="page-picture-wait" aria-hidden="true" />
      )}
    </span>
  );
}

/**
 * One static frame: the token of its kind (shared with the compare route's), the tab's slot with `b` or `a`, as the compare
 * route's (the two are never on screen at once in a tab), and the admin's origin, so its overlay says once that it is there
 * and whether it keeps frames apart (an older one ignores `static` and says it as the pane's does).
 */
function PictureFrame({ site, locale, path, changeset, kind, side, label }: { site: string; locale: string | null; path: string; changeset: string; kind: PreviewTokenKind; side: "before" | "after"; label: string }) {
  const { t } = useI18n();
  const { sites } = useSite();
  const templateOf = usePreviewTemplates();
  const token = usePreviewToken(site, changeset, kind);
  const tabSlot = useSyncExternalStore(TAB_SLOT.subscribe, () => TAB_SLOT.settled);
  const linkLocale = sites.find((s) => s.id === site)?.urlStrategy === "hostPerLocale" ? locale : null;
  const secret = token.data?.secret ?? null;
  const template = templateOf(site, linkLocale);
  const src = template && secret && tabSlot !== null ? previewLink(template, secret, path, window.location.origin, `${tabSlot}${side === "before" ? "b" : "a"}`, linkLocale, { static: true }) : null;
  const frame = useRef<HTMLIFrameElement>(null);
  useEffect(() => {
    const origin = template ? previewOrigin(template) : null;
    if (template === null || origin === null) return;
    const onMessage = (event: MessageEvent) => {
      if (event.origin !== origin || frame.current === null || event.source !== frame.current.contentWindow) return;
      const message = readPreviewMessage(event.data);
      if (message?.kind === "ready") PREVIEW_SUPPORT.set(supportKey(template, site), message.features.includes("compare") ? "compares" : "older");
    };
    window.addEventListener("message", onMessage);
    return () => window.removeEventListener("message", onMessage);
  }, [template, site]);
  if (src === null) return <span className="page-picture-wait" aria-hidden="true" />;
  return (
    <span className="page-picture-window">
      <iframe ref={frame} className="page-picture-frame" src={src} title={t("pictures.frame", { side: label, path })} tabIndex={-1} aria-hidden="true" loading="lazy" referrerPolicy="no-referrer" sandbox="allow-scripts allow-same-origin allow-forms" data-testid={`page-picture-${side}`} />
    </span>
  );
}
