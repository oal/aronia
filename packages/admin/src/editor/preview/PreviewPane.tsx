// The preview pane (docs/spec/13-admin.md#preview): the site in an iframe through a preview token for the form's layer
// (`preview.createToken`: the shared drafts, or the working changeset), at the configured preview route, opened at the
// entry's page in the form's locale. The token is made again before it expires (the page the pane shows is kept). After
// each save the site re-renders by itself: its bridge hears the stack's `change` event. An entry without a page of its
// own (an author, a menu) is previewed on the pages that use it (`entries.whereUsed`). The site is rendered at a real
// device width (a desktop's 1280 px, a tablet's 768, a phone's 390) and scaled down to fit the pane's width, saying so
// ("1280 px · shown at 68%"), as tall as the pane (the site scrolls inside the frame). The pane's controls: the device,
// reload, open in a new tab, and the editor's own (closing the preview sheet). The pane outlives the form it is beside:
// the editor switching entries keeps the frame, and a frame already showing the next entry's page isn't loaded again.
// A page the person navigates to inside the frame is resolved in the token's stack (the Query API) and its entry handed
// to the editor to follow (`onFollow`). Since M17-C the pane tells the page which of the form's fields it may edit in
// place (`aronia:fields`) and hands the edits that come back (`aronia:edit`, for those fields and following a person's
// activation in the frame where it adds anything) to the editor (`onEdit`), and says when the page loads again or the
// frame goes away (`onPageLoad`, M17-C2), which ends an edit whose end never came. A changeset that no longer takes
// edits has no preview: the pane says so, with the way back to the shared draft. Holds no rule: what the token may show, and what the site renders, are the
// core's and the site's.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { isAroniaError } from "@aronia-cms/client";
import { useCallback, useEffect, useMemo, useRef, useState, useSyncExternalStore, type ReactNode } from "react";
import { ToggleButton, ToggleButtonGroup } from "react-aria-components";
import { useApp, useSite, useWorkingIn } from "../../app.js";
import { useWorkingState } from "../../components/WorkingIn.js";
import { Icon, type IconName } from "../../components/icons.js";
import { ProblemNotice } from "../../components/Problem.js";
import { Badge, Button, EmptyState, SelectField } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { typeLabel, type FormModel } from "../../model/form.js";
import { usesByEntry } from "../../model/uses.js";
import type { EditorTarget } from "../session.js";
import type { PreviewPlace } from "../../api.js";
import {
  DEVICE_PIXELS,
  TAB_SLOT,
  previewLink,
  readPreviewMessage,
  samePath,
  sitePath,
  type DeviceWidth,
  type FocusRequest,
  type PageEdit,
  type PageFields,
  type PreviewChannel,
} from "./link.js";

const DEVICE_KEY = "aronia:preview-device";

function readDevice(): DeviceWidth {
  try {
    const stored = localStorage.getItem(DEVICE_KEY);
    return stored === "tablet" || stored === "phone" ? stored : "desktop";
  } catch {
    return "desktop";
  }
}

function writeDevice(device: DeviceWidth): void {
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

export interface PreviewPaneProps {
  channel: PreviewChannel;
  /** The preview route with `{token}` (Aronia:Admin:PreviewUrl). */
  template: string;
  site: string;
  target: EditorTarget;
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
  /** Extra controls at the toolbar's end (closing the preview sheet). */
  end?: ReactNode;
  /** The id of the pane's heading ("Preview"), for a sheet it sits in to be named by. */
  headingId?: string;
}

/** A page that uses an entry without a page of its own, to preview it there. */
export interface PreviewPage {
  id: string;
  title: string;
  type: string;
  path: string;
}

/**
 * The pages an entry without a page of its own previews on (`entries.whereUsed` in the form's layer and locale, each
 * page with an address once). The editor reads it too, to know whether there is anything to preview (the same query).
 */
export function usePreviewPages(target: EditorTarget, enabled: boolean) {
  const { t } = useI18n();
  const { api } = useApp();
  const changeset = target.changeset;
  const uses = useQuery({
    queryKey: ["preview-uses", target.entry, target.locale, changeset],
    enabled,
    queryFn: () => api.call("entries.whereUsed", { entry: target.entry, limit: 200, ...(changeset ? { changeset } : {}), ...(target.locale ? { locale: target.locale } : {}) }),
  });
  const pages = useMemo(() => {
    // The layer's references (the core leaves out other changesets'); a page with an address in it, once: its row in
    // the form's locale, else its invariant row, else its first (a row comes back per referring locale, and another
    // locale's address opens that locale's page, so it is only the last resort).
    const urlOf = (item: NonNullable<typeof uses.data>["items"][number]) => item.summary?.url ?? item.from.sys.url ?? null;
    const chosen = usesByEntry(uses.data?.items ?? [], target.locale, (item) => !!urlOf(item));
    return [...chosen.values()].map((item): PreviewPage => ({ id: item.from.id, title: item.summary?.title ?? item.from.sys.title ?? t("entry.untitled"), type: item.from.type, path: sitePath(urlOf(item)!) }));
  }, [uses.data, target.locale, t]);
  return { uses, pages };
}

/**
 * Whether a message from the frame follows a person's click or key press there, so a script in the previewed site can't
 * move the form's focus by itself: the frame has the focus (a click or key press in it puts it there; a gesture
 * elsewhere in the admin takes it away), and the browser reports a user activation (a frame's reaches the page that
 * frames it) where it reports one.
 */
/**
 * How long a focus from the page waits when its field can be edited on the page: a double-click there edits the
 * field in place, and the form taking the focus meanwhile would end that edit (M17-C3; Windows' default time).
 */
export const DOUBLE_CLICK_MS = 500;

function activated(frame: HTMLIFrameElement | null): boolean {
  if (frame === null || document.activeElement !== frame) return false;
  const activation = (navigator as Navigator & { userActivation?: { isActive: boolean } }).userActivation;
  return activation === undefined || activation.isActive;
}

export function PreviewPane({ channel, template, site, target, model, routed, url, title, onFocus, onFollow, fields = null, onEdit, onPageLoad, end, headingId }: PreviewPaneProps) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api, resolvePreview } = useApp();
  const { sites } = useSite();
  // A site with a host per locale: its paths name no locale, so the link and the resolver carry the form's.
  const linkLocale = sites.find((s) => s.id === site)?.urlStrategy === "hostPerLocale" ? (target.locale ?? null) : null;
  const changeset = target.changeset;
  const [device, setDevice] = useState<DeviceWidth>(readDevice);
  // The page the pane opens (the entry's, or one using it), and the page it shows now (the overlay says, after a load).
  const [chosen, setChosen] = useState<string | null>(null);
  const [showing, setShowing] = useState<string | null>(null);
  // The page the frame showed when the editor switched to an entry without a page of its own (a region of it clicked
  // there): kept while the pages that use the entry load, then chosen when it is one of them.
  const [carried, setCarried] = useState<string | null>(null);
  // Another entry (or locale, or layer) in the editor: what was chosen for the last one goes; the frame stays.
  const targetKey = `${target.entry}|${target.locale ?? ""}|${changeset ?? ""}`;
  const [forTarget, setForTarget] = useState(targetKey);
  if (forTarget !== targetKey) {
    setForTarget(targetKey);
    setChosen(null);
    setCarried(!routed && showing !== null ? showing : null);
  }
  const [nonce, setNonce] = useState(0);
  const [ready, setReady] = useState(false);

  const token = useQuery({
    queryKey: ["preview-token", site, changeset],
    queryFn: async () => {
      const created = await api.call("preview.createToken", changeset ? { site, changesets: [changeset] } : { site, shared: true });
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
  const { uses, pages } = usePreviewPages(target, !routed);
  useEffect(() => {
    if (carried === null || routed || uses.isPending) return;
    const page = pages.find((p) => samePath(p.path, carried));
    if (page) setChosen(page.path);
    setCarried(null);
  }, [carried, routed, uses.isPending, pages]);

  const start = chosen ?? (own !== null ? sitePath(own) : null) ?? carried;
  // The entry's page isn't known yet (its place in the layer's tree is being read).
  const startPending = start === null && routed && url === null && treeUrl.isPending;
  // A new token keeps the page the pane shows; the entry's page otherwise. Another entry whose page the frame shows
  // already (the person navigated there, and the editor followed), or whose page isn't known yet, keeps the frame as it
  // is: the same link, so nothing loads again.
  const linkPath = useRef<string | null>(null);
  const opened = useRef<{ secret: string | null; nonce: number; start: string | null }>({ secret: null, nonce: -1, start: null });
  const secret = token.data?.secret ?? null;
  if (secret !== opened.current.secret || nonce !== opened.current.nonce || start !== opened.current.start) {
    const fresh = start !== opened.current.start;
    const sameFrame = secret === opened.current.secret && nonce === opened.current.nonce;
    const keep = fresh && sameFrame && showing !== null && linkPath.current !== null && (start === null ? startPending : samePath(start, showing));
    if (!keep) linkPath.current = fresh || showing === null ? start : showing;
    opened.current = { secret, nonce, start };
  }
  // The tab's slot: another admin tab holding it (a duplicated tab) makes this one take a new one. Null until its
  // claim settled, so the first frame never loads with a slot a duplicated tab copied from a live one.
  const slot = useSyncExternalStore(TAB_SLOT.subscribe, () => TAB_SLOT.settled);
  const src = secret && linkPath.current && slot !== null ? previewLink(template, secret, linkPath.current, window.location.origin, slot, linkLocale) : null;
  // A new link loads a new page: linked again once its overlay says it is listening. The first `ready` after it is the
  // pane's own load (wherever the site took it), never a page to follow.
  const ownLoad = useRef(true);
  useEffect(() => {
    ownLoad.current = true;
    setReady(false);
    onPageLoadRef.current?.();
  }, [src, nonce]);

  // Messages from the site in the pane only (its window, the preview route's origin).
  const onFocusRef = useRef(onFocus);
  onFocusRef.current = onFocus;
  const onFollowRef = useRef(onFollow);
  onFollowRef.current = onFollow;
  const onEditRef = useRef(onEdit);
  onEditRef.current = onEdit;
  const onPageLoadRef = useRef(onPageLoad);
  onPageLoadRef.current = onPageLoad;
  // The fields the page may edit: sent when they change (the channel sends only what changed, and again after a load).
  useEffect(() => channel.fields(fields), [channel, fields]);
  const where = useRef({ site, secret, linkLocale });
  where.current = { site, secret, linkLocale };
  const showingRef = useRef<string | null>(null);
  const follows = useRef(0);
  useEffect(() => {
    // A page the person went to inside the frame: its entry in the token's stack, the latest navigation's only.
    const follow = (path: string) => {
      const { site: on, secret: token, linkLocale: inLocale } = where.current;
      const asked = ++follows.current;
      if (token === null || onFollowRef.current === undefined) return;
      void resolvePreview(on, path, token, inLocale).then((place) => {
        if (place !== null && asked === follows.current) onFollowRef.current?.(place);
      });
    };
    const onMessage = (event: MessageEvent) => {
      if (!channel.owns(event)) return;
      const message = readPreviewMessage(event.data);
      if (message?.kind === "ready") {
        const own = ownLoad.current;
        ownLoad.current = false;
        const before = showingRef.current;
        showingRef.current = message.path;
        setShowing(message.path);
        setReady(true);
        channel.ready(message.features);
        onPageLoadRef.current?.();
        if (!own && before !== null && !samePath(before, message.path)) follow(message.path);
      } else if (message?.kind === "focus" && activated(channel.element)) {
        window.clearTimeout(focusLater);
        const focus = message.focus;
        // A field the page can edit in place (the overlay edits, and the field was offered to it).
        if (channel.allowsEdit({ ...focus, value: "", phase: "start" })) focusLater = window.setTimeout(() => onFocusRef.current(focus), DOUBLE_CLICK_MS);
        else onFocusRef.current(focus);
      } else if (message?.kind === "edit" && channel.allowsEdit(message.edit)) {
        // A double-click started an edit in place: its first click's focus is dropped.
        if (message.edit.phase === "start") window.clearTimeout(focusLater);
        onEditRef.current?.(message.edit, activated(channel.element));
      }
    };
    // A focus waiting out the double-click time (for a field the page can edit).
    let focusLater: number | undefined;
    window.addEventListener("message", onMessage);
    return () => {
      window.clearTimeout(focusLater);
      window.removeEventListener("message", onMessage);
    };
  }, [channel, resolvePreview]);

  const frameRef = useCallback(
    (frame: HTMLIFrameElement | null) => {
      channel.attach(frame);
      // A new frame element loads its page anew; one going away takes its page with it.
      if (frame !== null) ownLoad.current = true;
      onPageLoadRef.current?.();
    },
    [channel],
  );

  // The device's width scaled down to fit the pane's width, as tall as the pane (set through the DOM: the page's CSP
  // allows no style attribute). The box around the frame takes the scaled size, so the focus ring it draws lines up.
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
      const width = DEVICE_PIXELS[device];
      const scale = Math.min(1, availWidth / width);
      frameBox.style.setProperty("--preview-box-width", `${Math.floor(width * scale)}px`);
      frameBox.style.setProperty("--preview-box-height", `${Math.floor(availHeight)}px`);
      inner.style.setProperty("--preview-scale", String(scale));
      inner.style.setProperty("--preview-width", `${width}px`);
      inner.style.setProperty("--preview-height", `${Math.ceil(availHeight / scale)}px`);
      const percent = Math.round(scale * 100);
      setShown((before) => (before?.width === width && before.percent === percent ? before : { width, percent }));
    };
    fit();
    if (typeof ResizeObserver !== "function") return;
    const observer = new ResizeObserver(fit);
    observer.observe(outer);
    return () => observer.disconnect();
  }, [device, src]);

  const openInTab = () => {
    if (!secret) return;
    const link = previewLink(template, secret, showing ?? linkPath.current ?? "/", null, null, linkLocale);
    if (link) window.open(link, "_blank", "noopener,noreferrer");
  };
  const reload = () => setNonce((n) => n + 1);

  const devices: { id: DeviceWidth; icon: IconName; label: string }[] = [
    { id: "desktop", icon: "desktop", label: t("preview.device.desktop") },
    { id: "tablet", icon: "tablet", label: t("preview.device.tablet") },
    { id: "phone", icon: "phone", label: t("preview.device.phone") },
  ];

  let body: ReactNode;
  if (token.isError && changeset !== null && isAroniaError(token.error) && token.error.reason === "changesetNotOpen") {
    body = <PreviewClosed changeset={changeset} />;
  } else if (token.isError) {
    body = (
      <div className="preview-state">
        <ProblemNotice error={token.error} />
      </div>
    );
  } else if (routed && own === null && chosen === null && !treeUrl.isPending) {
    body = (
      <div className="preview-state" data-testid="preview-no-address">
        <EmptyState icon="preview" title={t("preview.noAddress.title")}>
          <p>{t("preview.noAddress.text")}</p>
          <Button onPress={() => setChosen("/")}>{t("preview.frontPage")}</Button>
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
          </section>
        )}
      </div>
    );
  } else if (!src) {
    body = <p className="preview-state muted">{t("preview.loading")}</p>;
  } else {
    body = (
      <div className={`preview-stage preview-stage-${device}`} ref={stage}>
        <div className="preview-viewport" ref={box} data-testid="preview-viewport" data-device={device}>
          <div className="preview-sizer" ref={sizer}>
            <iframe
              key={nonce}
              ref={frameRef}
              className="preview-frame"
              src={src}
              title={t("preview.frameTitle", { title })}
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

  const scaleText = shown === null ? null : shown.percent < 100 ? t("preview.scaled", { width: i18n.number(shown.width), percent: i18n.number(shown.percent) }) : t("preview.actual", { width: i18n.number(shown.width) });
  return (
    <section className="preview-pane" aria-labelledby={headingId ?? "preview-heading"} data-testid="preview-pane">
      <div className="preview-toolbar" role="toolbar" aria-label={t("preview.toolbar")}>
        <span className="preview-where">
          <span className="preview-heading" id={headingId ?? "preview-heading"}>
            {t("preview.title")}
          </span>
          <PreviewLayer changeset={changeset} />
          {showing ?? linkPath.current ? <span className="preview-path mono">{showing ?? linkPath.current}</span> : null}
        </span>
        {!routed && chosen !== null && pages.length > 0 ? (
          <SelectField
            className="preview-page-select"
            label={t("preview.uses.pick")}
            hideLabel
            value={chosen}
            onChange={(path) => setChosen(path)}
            options={pages.map((p) => ({ id: p.path, label: p.title }))}
          />
        ) : null}
        <span className="preview-controls">
          <ToggleButtonGroup
            className="preview-devices"
            aria-label={t("preview.device")}
            selectionMode="single"
            disallowEmptySelection
            selectedKeys={[device]}
            onSelectionChange={(keys) => {
              const next = [...keys][0];
              if (next === "desktop" || next === "tablet" || next === "phone") {
                setDevice(next);
                writeDevice(next);
              }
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
          {scaleText && src ? (
            <span className="preview-scale" data-testid="preview-scale">
              {scaleText}
            </span>
          ) : null}
          <Button size="sm" variant="quiet" icon="reload" aria-label={t("preview.reload")} onPress={reload} isDisabled={!src} />
          <Button size="sm" variant="quiet" icon="external" aria-label={t("preview.openTab")} onPress={openInTab} isDisabled={!secret || !src} />
          {!routed && chosen !== null ? (
            <Button size="sm" variant="quiet" onPress={() => setChosen(null)}>
              {t("preview.uses.back")}
            </Button>
          ) : null}
          {end}
        </span>
      </div>
      {body}
    </section>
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

/** Which drafts the pane shows: the shared drafts (neutral) or the changeset's (its name, in the changeset colour). */
function PreviewLayer({ changeset }: { changeset: string | null }) {
  const { t } = useI18n();
  const working = useWorkingState();
  if (changeset === null) return <Badge className="preview-layer">{t("preview.layer.shared")}</Badge>;
  return (
    <Badge tone="changeset" className="preview-layer">
      {working.changeset === changeset ? working.title : t("preview.layer.changeset")}
    </Badge>
  );
}
