// The page on the stage (docs/spec/13-admin.md#preview): the site in an iframe through a preview token for the form's layer
// (`preview.createToken`: the shared drafts, or the working changeset), at the configured preview route, opened at the
// entry's page in the form's locale. The token is made again before it expires (the page shown is kept). After
// each save the site re-renders by itself: its bridge hears the stack's `change` event. An entry without a page of its
// own (an author, a menu) is shown on the pages that use it (`entries.whereUsed`): on the page, when there is one, else on
// the one picked. The site fills the stage at the stage's own width where that is a desktop's (1280 px) or more, and is drawn
// at 1280 and scaled down where it isn't; a tablet's 768 and a phone's 390 are drawn at their width. How it is shown, and
// what can be done with the page, is one button in the bar (`ViewMenu`, drawn into `viewSlot`). The pane outlives the form:
// the editor switching entries keeps the frame, and a frame already showing the next entry's page isn't loaded again.
// A page the person navigates to inside the frame is resolved in the token's stack (the Query API) and its entry handed
// to the editor to follow (`onFollow`). Since M17-C the pane tells the page which of the form's fields it may edit in
// place (`aronia:fields`) and hands the edits that come back (`aronia:edit`, for those fields and following a person's
// activation in the frame where it adds anything) to the editor (`onEdit`), and says when the page loads again or the
// frame goes away (`onPageLoad`, M17-C2), which ends an edit whose end never came. While the page loads, and when it can't
// be reached, the pane says so, with Try again and the way to the fields. A changeset that no longer takes
// edits has no preview: the pane says so, with the way back to the shared draft. Since M22-C the assistant's Point points at
// the page the pane shows (`usePointing`, the form's values for its own entry). Holds no rule: what the token may show, and what the site renders, are the
// core's and the site's.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useNavigate, useRouterState } from "@tanstack/react-router";
import { isAroniaError } from "@aronia-cms/client";
import { useEffect, useMemo, useRef, useState, type ReactNode, type Ref, type RefObject } from "react";
import { createPortal } from "react-dom";
import { ToggleButton, ToggleButtonGroup } from "react-aria-components";
import { useApp, useSite, useWorkingIn } from "../../app.js";
import { useWorkingState } from "../../components/WorkingIn.js";
import { Icon, type IconName } from "../../components/icons.js";
import { ProblemNotice } from "../../components/Problem.js";
import { Badge, Button, EmptyState } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { typeLabel, type FormModel } from "../../model/form.js";
import { usesByEntry } from "../../model/uses.js";
import type { EditorTarget } from "../session.js";
import type { PreviewPlace } from "../../api.js";
import { DEVICE_PIXELS, samePath, sitePath, type DeviceWidth, type FocusRequest, type PageEdit, type PageFields, type PreviewChannel } from "./link.js";
import { readDevice, useDeviceFit, usePreviewFrame, writeDevice } from "./frame.js";
import { useMediaQuery } from "./layout.js";
import { ViewMenu } from "./ViewMenu.js";
import { fullScreenSearch, hereInAdmin } from "./fullScreen.js";
import { usePointing, type PointedSession } from "../../assistant/pointing.js";
import type { JsonObject } from "../../model/diff.js";

export { DOUBLE_CLICK_MS } from "./frame.js";

export interface PreviewPaneProps {
  channel: PreviewChannel;
  /** The preview route with `{token}` (Aronia:Admin:PreviewUrl). */
  template: string;
  site: string;
  target: EditorTarget;
  /** The locale the pages that use an entry without locales of its own are shown in, when they have it (`usesLocale`). */
  usesLocale?: string | null;
  model: FormModel;
  /** The entry's type has a page of its own. */
  routed: boolean;
  /** The entry's address in the form's locale (`sys.url`), or null. */
  url: string | null;
  title: string;
  /** A region was clicked in the preview. */
  onFocus: (focus: FocusRequest) => void;
  /**
   * The person navigated inside the frame to a page: its entry and locale in the token's stack, for the editor to follow.
   * Never called for the pane's own loads (the entry's page, a page chosen, a reload, a token renewal).
   */
  onFollow?: (place: PreviewPlace) => void;
  /** The person went to a page inside the frame that is no entry's: its address and the way back to the entry's page, or null again. */
  onAway?: (away: Away | null) => void;
  /** The open form's fields the page may edit in place (`aronia:fields`, M17-C), or null for none. */
  fields?: PageFields | null;
  /**
   * A region's text edited in place, for one of `fields` (the channel checked): `active` when the frame's message follows
   * a person's click or key press there (the editor decides what needs it).
   */
  onEdit?: (edit: PageEdit, active: boolean) => void;
  /**
   * The frame's page loaded again (its overlay said it is listening, or the pane loads a new link), or the frame went
   * away: an edit open on the page ended without its end (M17-C2).
   */
  onPageLoad?: () => void;
  /** The form's values when the person points at its entry for the assistant (M22-C): Point in the panel points here. */
  pointValues?: (entry: string, locale: string | null) => PointedSession | null;
  /** Whether the page is on screen (the form may have the stage, or the drawer lie over it): Point is offered only then. */
  visible?: boolean;
  /** Where the button for how the page is shown is drawn: the bar's place for it. */
  viewSlot?: HTMLElement | null;
  /** Opens the entry's fields, offered where there is no page to show; left out where they aren't a press away. */
  onFields?: (() => void) | undefined;
}

/** Where the frame is when it shows no entry's page, and what goes back to the page it was opened at. */
export interface Away {
  path: string;
  back: () => void;
}

/** A page that uses an entry without a page of its own, to preview it there. */
export interface PreviewPage {
  id: string;
  title: string;
  type: string;
  path: string;
  /** The locale `path` is in, or null when it isn't known (the address its reference gives, which may be another locale's). */
  locale: string | null;
  /** The page's site (a shared entry is used on several), or null when it isn't known. */
  site: string | null;
}

/**
 * The pages an entry without a page of its own previews on (`entries.whereUsed` in the form's layer and locale, each
 * page with an address once). An entry without locales of its own has no form locale: `usesLocale` is then the one
 * wanted. The editor reads it too, to know whether there is anything to preview (the same query).
 */
export function usePreviewPages(target: EditorTarget, usesLocale: string | null, enabled: boolean) {
  const { t } = useI18n();
  const { api } = useApp();
  const changeset = target.changeset;
  const locale = target.locale ?? usesLocale;
  const uses = useQuery({
    queryKey: ["preview-uses", target.entry, locale, changeset],
    enabled,
    queryFn: () => api.call("entries.whereUsed", { entry: target.entry, limit: 200, ...(changeset ? { changeset } : {}), ...(locale ? { locale } : {}) }),
  });
  const pages = useMemo(() => {
    // The layer's references (the core leaves out other changesets'); a page with an address in it, once: its row in
    // the form's locale, else its invariant row, else its first (a row comes back per referring locale, and another
    // locale's address opens that locale's page, so it is only the last resort).
    const urlOf = (item: NonNullable<typeof uses.data>["items"][number]) => item.summary?.url ?? item.from.sys.url ?? null;
    const chosen = usesByEntry(uses.data?.items ?? [], locale, (item) => !!urlOf(item));
    return [...chosen.values()].map((item): PreviewPage => ({ id: item.from.id, title: item.summary?.title ?? item.from.sys.title ?? t("entry.untitled"), type: item.from.type, path: sitePath(urlOf(item)!), locale: item.summary?.url ? item.summary.locale : null, site: item.summary?.site ?? null }));
  }, [uses.data, locale, t]);
  return { uses, pages };
}

export function PreviewPane({ channel, template, site, target, usesLocale = null, model, routed, url, title, onFocus, onFollow, onAway, fields = null, onEdit, onPageLoad, pointValues, visible = true, viewSlot = null, onFields }: PreviewPaneProps) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const { sites } = useSite();
  const navigate = useNavigate();
  const here = useRouterState({ select: (s) => hereInAdmin(s.location.href) });
  const changeset = target.changeset;
  const [device, setDevice] = useState<DeviceWidth>(readDevice);
  // The page the pane opens (the entry's, or one using it).
  const [chosen, setChosen] = useState<string | null>(null);
  // The person asked for the list of pages that use the entry: one page alone isn't opened by itself then.
  const [listing, setListing] = useState(false);
  // The page the frame showed when the editor switched to an entry without a page of its own (a region of it clicked
  // there): kept while the pages that use the entry load, then chosen when it is one of them.
  const [carried, setCarried] = useState<string | null>(null);
  const [showingNow, setShowingNow] = useState<string | null>(null);
  // Another entry (or locale, or layer) in the editor: what was chosen for the last one goes; the frame stays.
  const targetKey = `${target.entry}|${target.locale ?? usesLocale ?? ""}|${changeset ?? ""}`;
  // The page the person went to in the frame that is no entry's.
  const [away, setAway] = useState<string | null>(null);
  const [forTarget, setForTarget] = useState(targetKey);
  if (forTarget !== targetKey) {
    setForTarget(targetKey);
    setChosen(null);
    setListing(false);
    setAway(null);
    setCarried(!routed && showingNow !== null ? showingNow : null);
  }

  // The entry's own page: its published address, else (a page not yet published) its place in the layer's tree.
  const treeUrl = useQuery({
    queryKey: ["preview-tree-url", site, target.entry, target.locale, changeset],
    enabled: routed && url === null,
    retry: false,
    queryFn: async () => {
      try {
        const tree = await api.call("sites.tree", { site, root: target.entry, depth: 0, changeset, locale: target.locale, limit: 1 });
        return tree.items.find((item) => item.id === target.entry)?.url ?? null;
      } catch {
        return null;
      }
    },
  });
  const own = routed ? (url ?? treeUrl.data ?? null) : null;
  // The pages on the pane's site (a shared entry's pages on other sites preview on theirs).
  const { uses, pages: allPages } = usePreviewPages(target, usesLocale, !routed);
  const pages = useMemo(() => allPages.filter((p) => p.site === null || p.site === site), [allPages, site]);
  // A site with a host per locale: its paths name no locale, so the link and the resolver carry the chosen page's, else
  // the form's. Before the pages are read, an entry without locales was opened from a page in `usesLocale`.
  const page = pages.find((p) => p.path === chosen);
  const linkLocale = sites.find((s) => s.id === site)?.urlStrategy === "hostPerLocale" ? (page ? (page.locale ?? target.locale) : (target.locale ?? usesLocale)) : null;
  useEffect(() => {
    if (carried === null || routed || uses.isPending) return;
    const page = pages.find((p) => samePath(p.path, carried));
    if (page) setChosen(page.path);
    setCarried(null);
  }, [carried, routed, uses.isPending, pages]);

  // One page uses the entry: that page, unasked.
  const only = pages.length === 1 ? pages[0]!.path : null;
  useEffect(() => {
    if (!routed && only !== null && chosen === null && carried === null && !listing) setChosen(only);
  }, [routed, only, chosen, carried, listing]);

  const start = chosen ?? (own !== null ? sitePath(own) : null) ?? carried;
  // The entry's page isn't known yet (its place in the layer's tree is being read).
  const startPending = start === null && routed && url === null && treeUrl.isPending;
  const pointRef = useRef<(focus: FocusRequest | null) => void>(() => undefined);
  const frame = usePreviewFrame({
    channel,
    template,
    site,
    changeset,
    linkLocale,
    start,
    startPending,
    onFocus,
    onFollow: (place) => {
      setAway(null);
      onFollow?.(place);
    },
    onNowhere: setAway,
    onShowing: (path) => setShowingNow(path),
    fields,
    ...(onEdit ? { onEdit } : {}),
    ...(onPageLoad ? { onPageLoad } : {}),
    onPoint: (focus) => pointRef.current(focus),
  });
  const { token, secret, src, showing, current, ready, home } = frame;
  useEffect(() => {
    if (away === null) return;
    onAway?.({
      path: away,
      back: () => {
        setAway(null);
        home();
      },
    });
    return () => onAway?.(null);
  }, [away, onAway, home]);
  // Pointing for the assistant (M22-C): the panel's Point points at the page the pane shows.
  pointRef.current = usePointing({ channel, ready, showing, changeset, visible, ...(pointValues ? { sessionOf: pointValues } : {}) });
  const small = useMediaQuery(SMALL_QUERY);
  // On a phone the first width is the window's own; elsewhere a desktop's, and the stage's where that is wider.
  const fit = useDeviceFit(device === "desktop" && small ? null : DEVICE_PIXELS[device], src, device === "desktop");

  // The full-screen preview at the page the pane shows, in its layer and locale (M22-A); Exit comes back here.
  const fullScreen = () => {
    if (!current) return;
    void navigate({ to: "/preview", search: fullScreenSearch({ site, changeset, path: current, locale: linkLocale ?? target.locale, from: here }) });
  };

  let body: ReactNode;
  if (token.isError && changeset !== null && isAroniaError(token.error) && token.error.reason === "changesetNotOpen") {
    body = <PreviewClosed changeset={changeset} />;
  } else if (token.isError) {
    body = (
      <div className="preview-state">
        <ProblemNotice error={token.error} />
        <Unreachable onRetry={() => void token.refetch()} onFields={onFields} />
      </div>
    );
  } else if (routed && own === null && chosen === null && !treeUrl.isPending) {
    body = (
      <div className="preview-state" data-testid="preview-no-address">
        <EmptyState icon="preview" title={t("preview.noAddress.title")}>
          <p>{t("preview.noAddress.text")}</p>
          <div className="buttons">
            {onFields ? (
              <Button variant="primary" onPress={onFields}>
                {t("drawer.fields")}
              </Button>
            ) : null}
            <Button onPress={() => setChosen("/")}>{t("preview.frontPage")}</Button>
          </div>
        </EmptyState>
      </div>
    );
  } else if (!routed && chosen === null && carried === null) {
    body = (
      <div className="preview-state" data-testid="preview-uses">
        {uses.isPending ? (
          <p className="muted">{t("common.loading")}</p>
        ) : uses.isError ? (
          <ProblemNotice error={uses.error} />
        ) : pages.length === 0 ? (
          <EmptyState icon="preview" title={t("preview.uses.none.title")}>
            <p>{t("preview.uses.none.text")}</p>
          </EmptyState>
        ) : (
          <section className="preview-uses" aria-labelledby="preview-uses-title">
            <h2 id="preview-uses-title" className="preview-uses-title">
              {t("preview.uses.title")}
            </h2>
            <p className="muted">{t("preview.uses.text")}</p>
            <ul className="preview-uses-list">
              {pages.map((page) => (
                <li key={page.id}>
                  <button type="button" className="preview-use" onClick={() => setChosen(page.path)}>
                    <span className="preview-use-title">{page.title}</span>
                    <span className="chip">{typeLabel(model, page.type)}</span>
                    <span className="preview-use-path mono">{page.path}</span>
                  </button>
                </li>
              ))}
            </ul>
            {onFields ? (
              <div className="buttons">
                <Button onPress={onFields}>{t("drawer.fields")}</Button>
              </div>
            ) : null}
          </section>
        )}
      </div>
    );
  } else if (!src) {
    body = <p className="preview-state muted">{t("preview.loading")}</p>;
  } else {
    body = (
      <>
        <PreviewStage className={`preview-stage preview-stage-${device}`} fit={fit} device={device} src={src} nonce={frame.nonce} frameRef={frame.frameRef} title={t("preview.frameTitle", { title })} ready={ready} showing={showing} />
        {ready ? null : <Opening key={`${src}|${frame.nonce}`} onRetry={frame.reload} onFields={onFields} />}
      </>
    );
  }

  const shown = fit.shown;
  const scaleText = shown === null ? null : shown.percent < 100 ? t("preview.scaled", { width: i18n.number(shown.width), percent: i18n.number(shown.percent) }) : t("preview.actual", { width: i18n.number(shown.width) });
  return (
    <section className="preview-pane" aria-label={t("preview.title")} data-testid="preview-pane">
      {body}
      {viewSlot
        ? createPortal(
            <ViewMenu
              device={device}
              onDevice={(next) => {
                setDevice(next);
                writeDevice(next);
              }}
              small={small}
              scale={src ? scaleText : null}
              pages={routed ? [] : pages}
              chosen={chosen}
              onPage={(path) => {
                setListing(path === null);
                setChosen(path);
              }}
              onReload={src ? frame.reload : null}
              onOpenTab={src && secret ? frame.openInTab : null}
              onFullScreen={src && current ? fullScreen : null}
            />,
            viewSlot,
          )
        : null}
    </section>
  );
}

/** A window this narrow is a phone's: the page is drawn at the window's own width. */
const SMALL_QUERY = "(max-width: 820px)";

/** How long the page may take before the stage offers another way. */
export const SLOW_PAGE_MS = 10_000;

/** Over the page until its overlay says it is there: that it is opening, and after a while that it doesn't answer, with what to do. */
function Opening({ onRetry, onFields }: { onRetry: () => void; onFields?: (() => void) | undefined }) {
  const { t } = useI18n();
  const [slow, setSlow] = useState(false);
  useEffect(() => {
    const timer = window.setTimeout(() => setSlow(true), SLOW_PAGE_MS);
    return () => window.clearTimeout(timer);
  }, []);
  return (
    <div className="preview-opening" role="status" data-testid="preview-opening" data-slow={slow ? "true" : undefined}>
      <p>{slow ? t("preview.slow") : t("preview.loading")}</p>
      {slow ? <Unreachable onRetry={onRetry} onFields={onFields} /> : null}
    </div>
  );
}

function Unreachable({ onRetry, onFields }: { onRetry: () => void; onFields?: (() => void) | undefined }) {
  const { t } = useI18n();
  return (
    <div className="buttons">
      <Button size="sm" onPress={onRetry} data-testid="preview-retry">
        {t("preview.tryAgain")}
      </Button>
      {onFields ? (
        <Button size="sm" onPress={onFields} data-testid="preview-to-fields">
          {t("drawer.fields")}
        </Button>
      ) : null}
    </div>
  );
}

/** The device control: Desktop, Tablet and Phone, a segmented group (the label shown beside the icon where it fits). */
export function DeviceControl({ device, onChange }: { device: DeviceWidth; onChange: (device: DeviceWidth) => void }) {
  const { t } = useI18n();
  const devices: { id: DeviceWidth; icon: IconName; label: string }[] = [
    { id: "desktop", icon: "desktop", label: t("preview.device.desktop") },
    { id: "tablet", icon: "tablet", label: t("preview.device.tablet") },
    { id: "phone", icon: "phone", label: t("preview.device.phone") },
  ];
  return (
    <ToggleButtonGroup
      className="preview-devices"
      aria-label={t("preview.device")}
      selectionMode="single"
      disallowEmptySelection
      selectedKeys={[device]}
      onSelectionChange={(keys) => {
        const next = [...keys][0];
        if (next === "desktop" || next === "tablet" || next === "phone") onChange(next);
      }}
    >
      {devices.map((d) => (
        <ToggleButton key={d.id} id={d.id} className="preview-device" aria-label={d.label} data-testid={`preview-device-${d.id}`}>
          <Icon name={d.icon} />
          <span className="preview-device-label" aria-hidden="true">
            {d.label}
          </span>
        </ToggleButton>
      ))}
    </ToggleButtonGroup>
  );
}

/**
 * Whether the keyboard has brought the focus into the frame in this box. The browser gives it to something in the page
 * itself, and then nothing here matches `:focus-within`: this window only hears that it lost the focus to the frame.
 */
function useFrameFocus(box: RefObject<HTMLElement | null>): boolean {
  const [inFrame, setInFrame] = useState(false);
  useEffect(() => {
    let tabbed = false;
    const onKey = (event: KeyboardEvent) => void (tabbed = event.key === "Tab");
    const onPointer = () => void (tabbed = false);
    let asked: ReturnType<typeof setTimeout> | undefined;
    const onBlur = () => {
      if (!tabbed) return;
      tabbed = false;
      // The frame is the active element only once this event is over.
      asked = setTimeout(() => {
        const active = document.activeElement;
        setInFrame(active instanceof HTMLIFrameElement && box.current?.contains(active) === true);
      });
    };
    const onFocus = () => {
      clearTimeout(asked);
      setInFrame(false);
    };
    window.addEventListener("keydown", onKey, true);
    window.addEventListener("pointerdown", onPointer, true);
    window.addEventListener("blur", onBlur);
    window.addEventListener("focus", onFocus);
    return () => {
      clearTimeout(asked);
      window.removeEventListener("keydown", onKey, true);
      window.removeEventListener("pointerdown", onPointer, true);
      window.removeEventListener("blur", onBlur);
      window.removeEventListener("focus", onFocus);
    };
  }, [box]);
  return inFrame;
}

/** The stage the frame is drawn on: the viewport box at the scaled size, the sizer at the device's, the sandboxed frame. */
export function PreviewStage({
  className,
  fit,
  device,
  src,
  nonce,
  frameRef,
  title,
  ready,
  showing,
}: {
  className: string;
  fit: { stage: RefObject<HTMLDivElement | null>; box: RefObject<HTMLDivElement | null>; sizer: RefObject<HTMLDivElement | null> };
  device: DeviceWidth;
  src: string;
  nonce: number;
  frameRef: Ref<HTMLIFrameElement>;
  title: string;
  ready: boolean;
  showing: string | null;
}) {
  const byKeyboard = useFrameFocus(fit.box);
  return (
    <div className={className} ref={fit.stage}>
      <div className="preview-viewport" ref={fit.box} data-focus-ring={byKeyboard ? "true" : undefined} data-testid="preview-viewport" data-device={device}>
        <div className="preview-sizer" ref={fit.sizer}>
          <iframe
            key={nonce}
            ref={frameRef}
            className="preview-frame"
            src={src}
            title={title}
            data-testid="preview-frame"
            data-ready={ready ? "true" : "false"}
            data-showing={showing ?? undefined}
            referrerPolicy="no-referrer"
            sandbox="allow-scripts allow-same-origin allow-forms allow-popups allow-popups-to-escape-sandbox"
          />
        </div>
      </div>
    </div>
  );
}

/**
 * The pane's changeset was published or abandoned, so it has no preview (`preview.createToken` answered
 * `changesetNotOpen`): the frame is told (the switch's alert), and the pane says so with the way back to the shared
 * draft (the switch's guarded move, so the open form is asked first).
 */
function PreviewClosed({ changeset }: { changeset: string }) {
  const { t } = useI18n();
  const client = useQueryClient();
  const { setChangeset, noteClosed } = useWorkingIn();
  const working = useWorkingState();
  useEffect(() => {
    noteClosed(changeset);
    void client.invalidateQueries({ queryKey: ["changeset", changeset] });
  }, [changeset, noteClosed, client]);
  const title = working.changeset === changeset ? working.title : t("working.aChangeset");
  return (
    <div className="preview-state" data-testid="preview-closed">
      <EmptyState icon="alert" title={t("preview.closed.title", { title })}>
        {t("preview.closed.text")}
      </EmptyState>
      <Button
        variant="primary"
        onPress={() =>
          void setChangeset(null).then((switched) => {
            // The pane's content goes with the changeset: the focus goes to the page's main area, not the document.
            if (switched) document.getElementById("main")?.focus();
          })
        }
      >
        {t("working.backToShared")}
      </Button>
    </div>
  );
}

/**
 * Which drafts the preview shows: the shared drafts (neutral) or the changeset's (its name, in the changeset colour):
 * `title` when the caller read it, else the working changeset's when it is that one.
 */
export function PreviewLayer({ changeset, title = null }: { changeset: string | null; title?: string | null }) {
  const { t } = useI18n();
  const working = useWorkingState();
  if (changeset === null) return <Badge className="preview-layer">{t("preview.layer.shared")}</Badge>;
  return (
    <Badge tone="changeset" className="preview-layer">
      <span className="preview-layer-name">{title ?? (working.changeset === changeset ? working.title : t("preview.layer.changeset"))}</span>
    </Badge>
  );
}
