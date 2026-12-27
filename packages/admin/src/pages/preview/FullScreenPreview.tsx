// The full-screen preview (M22-A, docs/spec/13-admin.md#full-screen-m22-a): the site at the whole window through the
// pane's frame (its token, slot, link and following: `usePreviewFrame`), with the admin reduced to the bar along the
// bottom edge. The address is its state (`site`, `layer`, `path`, `locale`; `from` for Exit): a page the person goes to
// in the frame replaces `path` (and `locale`), so a reload, Back and a shared link land on the same page and layer. The
// page's entry (the path resolved in the token's stack) gets an editor session without a form, which takes edits from
// the page as the editor's form does (`usePageEdits`: `set`, autosave as patches, the core's leases, history and
// conflicts; `PageSessions`, around all this); its lease is taken when the person first edits on the page. An edit that
// couldn't be saved is kept past its page, and the bar leads back to it; one that needs the person is resolved in the
// entry editor, which takes the session over. A region of another entry clicked there (a
// link's with Alt-click) offers Edit {title}. Nothing else of the admin is drawn (the shell leaves this route bare).
// With the assistant (M22-C) the bar has its button, and its panel is a window over the site's corner (a sheet on a
// phone): its Point points at the page through the frame's channel, each turn says which page is shown and in which
// layer, and the preview follows the conversation's changeset (a write the assistant makes in another layer than the
// one shown switches the address's layer to it, so the page shows its changes as they land). Since M23 any field of the
// page's entry can be edited here: plain text in place, the rest over the page (`FieldSurface`) on a double-click, Enter
// or Alt-click, or from the bar's Edit {field} after a click; on a phone a tap selects, and the bar opens the drawer.
// A site whose overlay doesn't open fields (an older package) keeps what it had. Holds no rule.
import { RolesNotCounting } from "../../components/Shell.js";
import { useQuery } from "@tanstack/react-query";
import { Link, useNavigate } from "@tanstack/react-router";
import { useCallback, useEffect, useMemo, useRef, useState, type RefObject } from "react";
import { mayRun, useAccess, useApp, usePreviewTemplate, useSite } from "../../app.js";
import { Button, EmptyState, Notice } from "../../components/ui.js";
import { useDocumentTitle, useI18n } from "../../i18n/i18n.js";
import { changesetTitle } from "../../model/review.js";
import { siteLabel } from "../../model/site.js";
import { readForm } from "../../model/form.js";
import { useMediaQuery } from "../../editor/preview/layout.js";
import { DEVICE_PIXELS, PreviewChannel, previewOrigin, samePath, type DeviceWidth, type FocusRequest } from "../../editor/preview/link.js";
import { readDevice, useDeviceFit, usePreviewFrame, writeDevice } from "../../editor/preview/frame.js";
import { layerOf, type FullScreenSearch } from "../../editor/preview/fullScreen.js";
import { PreviewStage } from "../../editor/preview/PreviewPane.js";
import { ProblemNotice } from "../../components/Problem.js";
import { PageSessions, usePageSessions, type ShownPage } from "./PageSessions.js";
import { useDrawer, type OpenField } from "./FieldSurface.js";
import { PreviewBar } from "./PreviewBar.js";
import { AssistantButton, AssistantPanel } from "../../assistant/AssistantPanel.js";
import { useAssistantIfAny } from "../../assistant/AssistantProvider.js";
import { usePointing } from "../../assistant/pointing.js";
import type { JsonObject } from "../../assistant/wire.js";

/** Where the bar's fold is remembered (per browser). */
export const FOLD_KEY = "aronia:preview-bar";

function readFolded(): boolean {
  try {
    return localStorage.getItem(FOLD_KEY) === "folded";
  } catch {
    return false;
  }
}

function writeFolded(folded: boolean): void {
  try {
    if (folded) localStorage.setItem(FOLD_KEY, "folded");
    else localStorage.removeItem(FOLD_KEY);
  } catch {
    // Without storage the fold lasts as long as the page.
  }
}

/** The width below which the bar is a phone's: no device control (the phone is the device). */
export const PHONE_QUERY = "(max-width: 759px)";

/** The page: the full-screen preview for the address, or why there is none. */
export function FullScreenPreviewPage({ search }: { search: FullScreenSearch }) {
  const { t, lang } = useI18n();
  const access = useAccess();
  const { sites } = useSite();
  // The site's preview address (a host per locale: the locale's); a site without one has no full screen, and says so.
  const template = usePreviewTemplate(search.site ?? null, search.locale ?? null);
  const origin = template ? previewOrigin(template) : null;
  // One channel for the page; the frame gives it its site's origin.
  const channel = useMemo(() => new PreviewChannel(), []);
  const onEditor = useRef<((path: string) => void) | null>(null);
  const onClosed = useRef<((field: OpenField) => void) | null>(null);
  const known = search.site ? sites.find((s) => s.id === search.site) : undefined;
  if (known && !template) {
    const site = siteLabel(known, lang);
    return (
      <main className="fs-missing" id="main">
        <h1 className="visually-hidden">{t("fullScreen.noPreview.title", { site })}</h1>
        <EmptyState icon="preview" title={t("fullScreen.noPreview.title", { site })}>
          <p data-testid="fs-no-preview">{t("fullScreen.noPreview.text", { site, key: `Aronia:Sites:${known.id}:PreviewUrl` })}</p>
          <p>
            <Link to="/">{t("notFound.home")}</Link>
          </p>
        </EmptyState>
      </main>
    );
  }
  if (!template || origin === null || !search.site || !mayRun(access.data, "preview.createToken")) {
    return (
      <main className="fs-missing" id="main">
        <h1 className="visually-hidden">{t("fullScreen.noSite.title")}</h1>
        <RolesNotCounting />
        <EmptyState icon="preview" title={t("fullScreen.noSite.title")}>
          <p>{t("fullScreen.noSite.text")}</p>
          <p>
            <Link to="/">{t("notFound.home")}</Link>
          </p>
        </EmptyState>
      </main>
    );
  }
  return (
    <PageSessions channel={channel} onEditor={onEditor} onClosed={onClosed}>
      <WithAssistant search={search} site={search.site} template={template} channel={channel} onEditor={onEditor} onClosed={onClosed} />
    </PageSessions>
  );
}

/** What the surface of an open field asks of the view: the field in the entry's form, and where the focus goes as it closes. */
interface SurfaceEnds {
  onEditor: RefObject<((path: string) => void) | null>;
  onClosed: RefObject<((field: OpenField) => void) | null>;
}

/**
 * The full screen and, beside it (outside the part drawn anew for each layer, so a switch to the assistant's changeset
 * keeps the conversation's window as it is), the assistant's window with the page shown as its context.
 */
function WithAssistant({ search, site, template, channel, onEditor, onClosed }: { search: FullScreenSearch; site: string; template: string; channel: PreviewChannel } & SurfaceEnds) {
  const [page, setPage] = useState<JsonObject | null>(null);
  const { t } = useI18n();
  const navigate = useNavigate();
  const shown = layerOf(search);
  const searchRef = useRef(search);
  searchRef.current = search;
  const shownRef = useRef(shown);
  shownRef.current = shown;
  const showLayer = useCallback((layer: string | null) => void navigate({ to: "/preview", search: { ...searchRef.current, layer: layer ?? "shared" }, replace: true }), [navigate]);
  // The preview follows the conversation's changeset: a write the assistant makes in another layer shows that layer, as
  // long as the person still looks at the layer the conversation last showed (where its turn started, or what it followed
  // to). A layer the person chose meanwhile stays: the panel offers the changeset instead. While the person is editing on
  // the page the switch waits (it would take the field from under their caret) and happens when the edit ends.
  const assistant = useAssistantIfAny();
  const subscribeWrites = assistant?.subscribeWrites;
  const running = assistant?.running ?? false;
  const lastShown = useRef(shown);
  const [followed, setFollowed] = useState<string | null>(null);
  const [offer, setOffer] = useState<string | null>(null);
  const [editingOnPage, setEditingOnPage] = useState(false);
  const editingRef = useRef(editingOnPage);
  editingRef.current = editingOnPage;
  const deferred = useRef<string | null>(null);
  const follow = useCallback(
    (changeset: string) => {
      lastShown.current = changeset;
      setFollowed(changeset);
      setOffer(null);
      showLayer(changeset);
    },
    [showLayer],
  );
  useEffect(() => {
    if (editingOnPage || deferred.current === null) return;
    const next = deferred.current;
    deferred.current = null;
    if (next === shownRef.current) return;
    // The person went to another layer meanwhile: theirs stays, and the changeset is offered.
    if (shownRef.current === lastShown.current) follow(next);
    else setOffer(next);
  }, [editingOnPage, follow]);
  useEffect(() => {
    if (!running) return;
    lastShown.current = shownRef.current;
    setOffer(null);
  }, [running]);
  useEffect(() => {
    if (!subscribeWrites) return;
    return subscribeWrites((write) => {
      if (write.changeset === null || write.changeset === shownRef.current) return;
      if (shownRef.current !== lastShown.current) setOffer(write.changeset);
      else if (editingRef.current) deferred.current = write.changeset;
      else follow(write.changeset);
    });
  }, [subscribeWrites, follow]);
  // The conversation ended (New conversation, signing out): nothing of it is followed or offered any more.
  const none = (assistant?.conversation.changeset ?? null) === null;
  useEffect(() => {
    if (!none) return;
    deferred.current = null;
    setFollowed(null);
    setOffer(null);
  }, [none]);
  // Its changeset takes no more changes (abandoned): no preview of it opens, so the page goes to the shared drafts.
  const onFinished = useCallback((changeset: string) => (shownRef.current === changeset ? showLayer(null) : undefined), [showLayer]);
  const banner =
    offer !== null && offer !== shown ? (
      <Notice tone="info" title={t("fullScreen.assistant.offer.title")} testId="assistant-follow-offer">
        <p>{t("fullScreen.assistant.offer.text")}</p>
        <div className="assistant-switch-actions">
          <Button size="sm" variant="primary" onPress={() => showLayer(offer)} data-testid="assistant-follow-yes">
            {t("fullScreen.assistant.offer.show")}
          </Button>
          <Button size="sm" variant="quiet" onPress={() => setOffer(null)}>
            {t("assistant.switch.no")}
          </Button>
        </div>
      </Notice>
    ) : followed !== null && followed === shown ? (
      <Notice tone="info" testId="assistant-followed">
        <p>{t("fullScreen.assistant.followed")}</p>
        <div className="assistant-switch-actions">
          <Button size="sm" variant="quiet" onPress={() => showLayer(null)} data-testid="assistant-followed-shared">
            {t("fullScreen.assistant.showShared")}
          </Button>
        </div>
      </Notice>
    ) : null;
  return (
    <>
      <FullScreen key={`${site}|${search.layer ?? ""}`} search={search} site={site} template={template} channel={channel} onContext={setPage} onEditing={setEditingOnPage} onEditor={onEditor} onClosed={onClosed} />
      <AssistantPanel variant="window" {...(page ? { context: page } : {})} banner={banner} onFinished={onFinished} />
    </>
  );
}

function FullScreen({
  search,
  site,
  template,
  channel,
  onContext,
  onEditing,
  onEditor,
  onClosed,
}: {
  search: FullScreenSearch;
  site: string;
  template: string;
  channel: PreviewChannel;
  onContext: (context: JsonObject | null) => void;
  /** Whether the person is editing on the page now (the assistant's following waits for it). */
  onEditing: (editing: boolean) => void;
} & SurfaceEnds) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api, resolvePreview } = useApp();
  const { sites } = useSite();
  const navigate = useNavigate();
  const changeset = layerOf(search);
  const path = search.path ?? "/";
  const locale = search.locale ?? null;
  const linkLocale = sites.find((s) => s.id === site)?.urlStrategy === "hostPerLocale" ? locale : null;
  const [device, setDevice] = useState<DeviceWidth>(readDevice);
  const phone = useMediaQuery(PHONE_QUERY);
  const [folded, setFolded] = useState(readFolded);
  const drawer = useDrawer();
  const { page: open, kept, show, discard, toShared, field, setField, changeField, surface } = usePageSessions();
  /** Whether the field open may close for something else (it asks over what isn't finished in it). */
  const mayLeave = () => surface.current?.mayLeave() ?? true;
  // A region clicked in the frame: offered as Edit {field} for the page's own (it opens over the page), else as Edit
  // {title} (it opens the editor at that field).
  const [offer, setOffer] = useState<FocusRequest | null>(null);

  // The address follows the frame: a page the person went to (or the site took the frame to) replaces `path`.
  const searchRef = useRef(search);
  searchRef.current = search;
  const replaceSearch = useCallback((patch: FullScreenSearch) => void navigate({ to: "/preview", search: { ...searchRef.current, ...patch }, replace: true }), [navigate]);
  const pathRef = useRef(path);
  pathRef.current = path;
  // The session open for another layer's page (this view was just drawn for a new one) isn't this page's.
  const page = open !== null && open.target.changeset === changeset ? open : null;
  const pageRef = useRef(page);
  pageRef.current = page;
  const pageFields = page?.fields ?? null;
  const fields = useMemo(() => (pageFields === null ? null : { ...pageFields, open: drawer ? ("tap" as const) : ("double" as const) }), [pageFields, drawer]);
  /** What a region's field is called where it opens over the page; null where it doesn't (another entry's, no such field, an older overlay). */
  const opens = (focus: FocusRequest): string | null => {
    const now = pageRef.current;
    if (now === null || !channel.has("open") || focus.entry !== now.entry || (now.target.locale !== null && focus.locale !== now.target.locale)) return null;
    return now.nameOf(focus.path);
  };
  const openField = (focus: FocusRequest, from: "page" | "bar") => setField({ path: focus.path, region: { path: focus.path, locale: focus.locale, rect: focus.rect ?? null }, from });
  const frame = usePreviewFrame({
    channel,
    template,
    site,
    changeset,
    linkLocale,
    start: path,
    onFocus: (focus) => {
      // The one open: a click on its own region changes nothing.
      if (field !== null && focus.entry === pageRef.current?.entry && focus.path === field.region.path) return;
      if (!mayLeave()) return;
      if (opens(focus) !== null && (focus.open || field !== null)) {
        // On a phone the bar, hidden by the drawer, keeps offering the field: closing it goes back there.
        setOffer(drawer ? focus : null);
        openField(focus, drawer ? "bar" : "page");
        return;
      }
      setField(null);
      setOffer(focus);
    },
    onRegion: (region) => {
      if (field === null || region.path !== field.region.path || region.entry !== pageRef.current?.entry) return;
      if (region.ended === "escape") surface.current?.escape();
      // A tap beside the fields on a phone may be meant for the page: there the drawer closes by its own means.
      else if (region.ended === "away") {
        if (!drawer && mayLeave()) changeField((open) => (open.region.path === region.path ? null : open));
      }
      // The region moved: only that, of the field open now (it may have closed, or another opened, since this was drawn).
      else changeField((open) => (open.region.path === region.path ? { ...open, region: { ...open.region, rect: region.rect } } : open));
    },
    onShowing: (shown) => {
      setOffer(null);
      if (!samePath(shown, pathRef.current)) {
        setField(null);
        replaceSearch({ path: shown });
      }
      else pageRef.current?.loaded();
    },
    fields,
    onEdit: (edit, active) => pageRef.current?.onEdit(edit, active),
    onPageLoad: () => pageRef.current?.endEdit(),
    onPoint: (focus) => pointRef.current(focus),
  });
  // Pointing for the assistant (M22-C): the chip labelled from the page's session when it is the page's entry, which is
  // saved before the turn (the host reads the value).
  const pointRef = useRef<(focus: FocusRequest | null) => void>(() => undefined);
  pointRef.current = usePointing({
    channel,
    ready: frame.ready,
    showing: frame.showing,
    changeset,
    sessionOf: (entry, at) => {
      const now = pageRef.current;
      if (now !== null && now.entry === entry && (at === null || placeLocaleRef.current === null || at === placeLocaleRef.current)) return now.read();
      // Another entry with an edit kept from its own page: that edit isn't saved, so the host would read the old value.
      const left = kept.find((k) => k.entry === entry && k.target.changeset === changeset && (at === null || k.target.locale === null || at === k.target.locale));
      return left?.read() ?? null;
    },
  });
  const fit = useDeviceFit(phone || device === "desktop" ? null : DEVICE_PIXELS[device], frame.src);

  // The page's entry in the token's stack (the Query API with the frame's token), and its locale into the address.
  const place = useQuery({
    queryKey: ["full-screen-place", site, changeset, path, linkLocale],
    enabled: frame.secret !== null,
    retry: false,
    queryFn: () => resolvePreview(site, path, frame.secret!, linkLocale),
  });
  const placeLocale = place.data?.locale ?? null;
  const placeLocaleRef = useRef(placeLocale);
  placeLocaleRef.current = placeLocale;
  useEffect(() => {
    if (placeLocale !== null && placeLocale !== locale) replaceSearch({ locale: placeLocale });
  }, [placeLocale, locale, replaceSearch]);
  const entryId = place.data?.entry ?? null;
  const entry = useQuery({
    queryKey: ["full-screen-entry", entryId, placeLocale, changeset],
    enabled: entryId !== null,
    retry: false,
    staleTime: Number.POSITIVE_INFINITY,
    gcTime: 0,
    refetchOnWindowFocus: false,
    queryFn: () => api.call("entries.get", { entry: entryId!, locale: placeLocale, changeset }),
  });
  const schema = useQuery({ queryKey: ["schema"], queryFn: () => api.call("schema.get"), staleTime: 5 * 60_000 });
  const model = useMemo(() => readForm(schema.data?.manifest, i18n.lang), [schema.data, i18n.lang]);
  const type = entry.data ? model.types.get(entry.data.type) : undefined;
  const shownEntry = entryId !== null && entry.data?.id === entryId ? entry.data : null;
  const shown = useMemo((): ShownPage | null => {
    if (!shownEntry || !type) return null;
    const at = type.localized ? (shownEntry.locale ?? placeLocale) : null;
    return { initial: shownEntry, type, model, target: { entry: shownEntry.id, locale: at, changeset }, place: { site, path, locale: placeLocale } };
  }, [shownEntry, type, model, changeset, site, path, placeLocale]);
  useEffect(() => show(shown), [show, shown]);
  useEffect(() => () => show(null), [show]);
  const target = shown?.target ?? null;

  // The changeset's title for the layer's badge.
  const layer = useQuery({ queryKey: ["changeset", changeset], enabled: changeset !== null, retry: false, queryFn: () => api.call("changesets.get", { changeset: changeset! }) });
  // The title of another entry whose region was clicked.
  const otherEntry = offer !== null && offer.entry !== entryId ? offer.entry : null;
  const other = useQuery({
    queryKey: ["full-screen-other", otherEntry, offer?.locale ?? null, changeset],
    enabled: otherEntry !== null,
    retry: false,
    queryFn: () => api.call("entries.get", { entry: otherEntry!, locale: offer?.locale ?? null, changeset }),
  });

  const title = page?.title ?? shownEntry?.sys.title ?? null;

  // The assistant's context: the page shown, in which layer (08: context from the admin).
  const shownPath = frame.current ?? path;
  useEffect(() => {
    const context: JsonObject = { layer: changeset ?? "shared", page: { site, path: shownPath, ...(placeLocale ? { locale: placeLocale } : {}), ...(entryId ? { entry: entryId } : {}) } };
    onContext(context);
  }, [onContext, changeset, site, shownPath, placeLocale, entryId]);
  useEffect(() => () => onContext(null), [onContext]);
  const editingNow = (page?.editing ?? null) !== null || field !== null;
  useEffect(() => onEditing(editingNow), [onEditing, editingNow]);
  useEffect(() => () => onEditing(false), [onEditing]);
  useDocumentTitle(title ? t("fullScreen.heading", { title }) : t("preview.title"));
  // Opens an entry's form in the layer shown: the sessions' leave check writes first, and hands over what isn't saved there.
  const editAt = (to: { entry: string; locale: string | null; field?: string }) => {
    if (changeset === null) toShared();
    void navigate({ to: "/entries/$id", params: { id: to.entry }, search: { ...(to.locale ? { locale: to.locale } : {}), ...(changeset ? { changeset } : {}), mode: "edit", ...(to.field ? { field: to.field } : {}) } });
  };
  const offerTitle = offer === null ? null : offer.entry === entryId ? (title ?? t("entry.untitled")) : (other.data ? (other.data.sys.title ?? t("entry.untitled")) : null);
  // On a phone the region tapped is outlined until something else is (an open field outlines its own).
  const ownOffer = offer !== null && frame.ready ? opens(offer) : null;
  const outlined = drawer && field === null && offer !== null && ownOffer !== null ? offer : null;
  useEffect(() => {
    if (outlined === null) return;
    channel.highlight({ entry: outlined.entry, path: outlined.path });
    return () => channel.highlight({ entry: null });
  }, [channel, outlined]);
  const editing = page?.editing ?? null;
  useEffect(() => {
    if (editing !== null) setOffer(null);
  }, [editing]);
  onEditor.current = (at) => {
    if (page) editAt({ entry: page.entry, locale: page.target.locale, field: at });
  };
  onClosed.current = (closed) => {
    // After the bar is drawn again (a drawer hides it).
    requestAnimationFrame(() => {
      const at = document.activeElement;
      if (at !== null && at !== document.body && at !== document.documentElement) return;
      const button = closed.from === "bar" ? document.querySelector<HTMLElement>("[data-testid=fs-edit-other]") : null;
      (button ?? channel.element)?.focus();
    });
  };
  const offered = (() => {
    if (offer === null) return null;
    if (ownOffer !== null) return { title: ownOffer, onPress: () => (mayLeave() ? openField(offer, "bar") : undefined) };
    return offerTitle !== null ? { title: offerTitle, onPress: () => editAt({ entry: offer.entry, locale: offer.locale, field: offer.path }) } : null;
  })();
  const exit = () => {
    if (search.from) void navigate({ href: search.from });
    else void navigate({ to: "/" });
  };
  const needs = page?.state === "attention" ? page.needs : null;
  const saving = page?.state === "saving" ? t("editor.save.saving") : page?.state === "unsaved" ? t("editor.save.unsaved") : page?.state === "attention" ? t("editor.save.attention") : page?.state === "saved" ? t("editor.save.saved") : null;
  const frameTitle = t("preview.frameTitle", { title: title ?? path });

  let body;
  if (frame.token.isError) {
    body = (
      <div className="preview-state fs-state">
        <ProblemNotice error={frame.token.error} />
      </div>
    );
  } else if (!frame.src) {
    body = <p className="preview-state fs-state muted">{t("preview.loading")}</p>;
  } else {
    const drawn = phone ? "desktop" : device;
    body = <PreviewStage className={`preview-stage fs-stage preview-stage-${drawn}`} fit={fit} device={drawn} src={frame.src} nonce={frame.nonce} frameRef={frame.frameRef} title={frameTitle} ready={frame.ready} showing={frame.showing} />;
  }
  return (
    <main className="fs" id="main" data-testid="full-screen" data-folded={folded ? "true" : undefined} aria-labelledby="fs-heading">
      <h1 id="fs-heading" className="visually-hidden">
        {frameTitle}
      </h1>
      <PreviewBar
        changeset={changeset}
        changesetTitle={layer.data ? changesetTitle(layer.data, i18n) : null}
        language={locale ? i18n.languageName(locale) : null}
        title={title}
        path={frame.current ?? path}
        device={phone ? null : device}
        onDevice={(next) => {
          setDevice(next);
          writeDevice(next);
        }}
        onReload={frame.src ? frame.reload : null}
        onEdit={target ? () => editAt({ entry: target.entry, locale: target.locale }) : null}
        other={offered}
        editing={editing}
        saving={saving}
        state={page?.state ?? null}
        onRetry={page?.retry ?? null}
        resolve={page && needs ? { label: needs.label, onPress: () => editAt({ entry: page.entry, locale: page.target.locale, field: needs.path }) } : null}
        heldBy={page?.heldBy ?? null}
        kept={kept.map((left) => ({
          key: left.key,
          title: left.title,
          onBack: () => replaceSearch({ site: left.place.site, layer: left.target.changeset ?? "shared", path: left.place.path, ...(left.place.locale ? { locale: left.place.locale } : {}) }),
          onDiscard: () => discard(left.key),
        }))}
        onOpenTab={frame.secret && frame.src ? frame.openInTab : null}
        onExit={exit}
        extra={<AssistantButton />}
        folded={folded}
        onFold={(next) => {
          setFolded(next);
          writeFolded(next);
        }}
      />
      {body}
    </main>
  );
}
