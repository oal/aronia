// Small pictures of an entry's first page before and after a changeset, on the changeset's page (M24-C,
// docs/spec/13-admin.md#comparing-on-the-pages-m24): two frames loaded static (`static=1`: no stream, no overlay; 07's
// "Pictures of pages"), drawn at the compare route's desktop width and scaled down, the whole pair a link to the compare
// route at the entry. They load only while on screen, and at most `PICTURES_LIVE` pairs at once (`PictureBudget`): over
// HTTP/1.1 a browser allows a host six connections, shared by every admin tab. An entry without a page on either side, or a
// page that can't be previewed, shows nothing. Holds no rule: the addresses and what each token reads are the core's.
import { useQuery } from "@tanstack/react-query";
import { Link } from "@tanstack/react-router";
import { createContext, useContext, useEffect, useMemo, useRef, useSyncExternalStore } from "react";
import { useApp, useSite } from "../../app.js";
import { useI18n } from "../../i18n/i18n.js";
import { entryPlaces } from "../../editor/preview/changesetPage.js";
import { usePreviewToken, type PreviewTokenKind } from "../../editor/preview/frame.js";
import { TAB_SLOT, previewLink } from "../../editor/preview/link.js";
import { Icon } from "../../components/icons.js";

/** How many pairs of pictures are live at once (the rest wait as placeholders until they are scrolled to). */
export const PICTURES_LIVE = 3;

/**
 * Which pairs of pictures may load: those on screen, the first `limit` of them in the page's order. A pair that leaves the
 * screen gives its place up (its frames go, and come back from the browser's cache when it returns).
 */
export class PictureBudget {
  private readonly shown = new Map<string, Element>();
  private readonly listeners = new Set<() => void>();
  private current: ReadonlySet<string> = new Set();

  constructor(readonly limit: number = PICTURES_LIVE) {}

  /** The pairs that may load now. */
  get live(): ReadonlySet<string> {
    return this.current;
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
    if (next.size === this.current.size && [...next].every((key) => this.current.has(key))) return;
    this.current = next;
    for (const listener of this.listeners) listener();
  }
}

const Budget = createContext<PictureBudget | null>(null);

/** The changeset page's pictures share one budget. */
export function PictureBudgetProvider({ children, limit = PICTURES_LIVE }: { children: React.ReactNode; limit?: number }) {
  const budget = useMemo(() => new PictureBudget(limit), [limit]);
  return <Budget.Provider value={budget}>{children}</Budget.Provider>;
}

/** Whether this pair may load: it is on screen and among the first of those that are. */
function useLive(id: string, element: React.RefObject<Element | null>): boolean {
  const budget = useContext(Budget);
  useEffect(() => {
    const at = element.current;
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
}

/**
 * The pair: Before and After pictures of the entry's first page, a link to the compare route at the entry. Nothing when the
 * site has no preview route or the person can't make preview tokens (the caller checks), or the entry has no page.
 */
export function PagePictures({ changeset, entry, title, published, place, created = false, takenDown = false }: PagePicturesProps) {
  const { t } = useI18n();
  const { api } = useApp();
  const box = useRef<HTMLDivElement>(null);
  const live = useLive(entry, box);
  const read = useQuery({
    queryKey: ["compare-places", changeset, entry, null, takenDown],
    enabled: place === undefined && live,
    retry: false,
    staleTime: 60_000,
    queryFn: () => entryPlaces(api, changeset, entry, null, takenDown, created),
  });
  const at = place !== undefined ? place : (read.data ?? null);
  // Known to have no page on either side: nothing at all.
  if ((place !== undefined || read.isSuccess) && (at === null || (at.before === null && at.after === null))) return null;
  const sides = published ? { before: t("compare.published.before"), after: t("compare.published.after") } : { before: t("compare.before"), after: t("compare.after") };
  return (
    <div className="page-pictures" ref={box} data-testid="page-pictures" data-live={live ? "true" : undefined}>
      <Link to="/changesets/$id/compare" params={{ id: changeset }} search={{ entry }} className="page-pictures-link">
        <span className="visually-hidden">{t("pictures.open", { title, path: at?.after ?? at?.before ?? "/" })}</span>
        <Picture side="before" label={sides.before} live={live} place={at} changeset={changeset} kind={published ? "before" : "published"} empty={created ? t("pictures.new") : t("pictures.none")} />
        <Icon name="chevronRight" />
        <Picture side="after" label={sides.after} live={live} place={at} changeset={changeset} kind={published ? "after" : "layer"} empty={takenDown ? t("pictures.down") : t("pictures.none")} />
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

/** One static frame: the token of its kind (shared with the compare route's), the tab's slot with `pb` or `pa`. */
function PictureFrame({ site, locale, path, changeset, kind, side, label }: { site: string; locale: string | null; path: string; changeset: string; kind: PreviewTokenKind; side: "before" | "after"; label: string }) {
  const { t } = useI18n();
  const { config } = useApp();
  const { sites } = useSite();
  const token = usePreviewToken(site, changeset, kind);
  const tabSlot = useSyncExternalStore(TAB_SLOT.subscribe, () => TAB_SLOT.settled);
  const linkLocale = sites.find((s) => s.id === site)?.urlStrategy === "hostPerLocale" ? locale : null;
  const secret = token.data?.secret ?? null;
  const src = config.previewUrl && secret && tabSlot !== null ? previewLink(config.previewUrl, secret, path, null, `${tabSlot}p${side === "before" ? "b" : "a"}`, linkLocale, { static: true }) : null;
  if (src === null) return <span className="page-picture-wait" aria-hidden="true" />;
  return (
    <span className="page-picture-window">
      <iframe className="page-picture-frame" src={src} title={t("pictures.frame", { side: label, path })} tabIndex={-1} aria-hidden="true" loading="lazy" referrerPolicy="no-referrer" sandbox="allow-scripts allow-same-origin allow-forms" data-testid={`page-picture-${side}`} />
    </span>
  );
}
