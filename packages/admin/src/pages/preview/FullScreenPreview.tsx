// The full-screen preview (M22-A, docs/spec/13-admin.md#full-screen-m22-a): the site at the whole window through the
// pane's frame (its token, slot, link and following: `usePreviewFrame`), with the admin reduced to the bar along the
// bottom edge. The address is its state (`site`, `layer`, `path`, `locale`; `from` for Exit): a page the person goes to
// in the frame replaces `path` (and `locale`), so a reload, Back and a shared link land on the same page and layer. The
// page's entry (the path resolved in the token's stack) gets an editor session without a form, which takes edits from
// the page as the editor's form does (`usePageEdits`: `set`, autosave as patches, the core's leases, history and
// conflicts); its lease is taken when the person first edits on the page. A region of another entry clicked there (a
// link's with Alt-click) offers Edit {title}. Nothing else of the admin is drawn (the shell leaves this route bare).
// Holds no rule.
import { useQuery } from "@tanstack/react-query";
import { Link, useNavigate } from "@tanstack/react-router";
import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, useSyncExternalStore } from "react";
import { mayRun, throughAgent, useAccess, useAdminClient, useApp, useSessionInfo, useSite } from "../../app.js";
import { EmptyState } from "../../components/ui.js";
import { useDocumentTitle, useI18n } from "../../i18n/i18n.js";
import { changesetTitle } from "../../model/review.js";
import { readForm, type FormModel, type TypeDef } from "../../model/form.js";
import { rightsFor, writes } from "../../model/rights.js";
import { titleOf } from "../../model/title.js";
import { releaseLeaseOnExit } from "../../api.js";
import { useLease } from "../../editor/lease.js";
import { EditorSession, type Entry, type EditorTarget, type SaveState } from "../../editor/session.js";
import { sessionOptions, useFormValue } from "../../editor/useFormValue.js";
import { useMediaQuery } from "../../editor/preview/layout.js";
import { DEVICE_PIXELS, PreviewChannel, previewOrigin, samePath, type DeviceWidth, type FocusRequest, type PageEdit, type PageFields } from "../../editor/preview/link.js";
import { readDevice, useDeviceFit, usePreviewFrame, writeDevice } from "../../editor/preview/frame.js";
import { layerOf, type FullScreenSearch } from "../../editor/preview/fullScreen.js";
import { usePageEdits } from "../../editor/preview/pageEdits.js";
import { PreviewStage } from "../../editor/preview/PreviewPane.js";
import { ProblemNotice } from "../../components/Problem.js";
import { PreviewBar } from "./PreviewBar.js";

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
  const { t } = useI18n();
  const { config } = useApp();
  const access = useAccess();
  const template = config.previewUrl;
  const origin = template ? previewOrigin(template) : null;
  const channel = useMemo(() => (origin ? new PreviewChannel(origin) : null), [origin]);
  if (!template || channel === null || !search.site || !mayRun(access.data, "preview.createToken")) {
    return (
      <main className="fs-missing" id="main">
        <h1 className="visually-hidden">{t("fullScreen.noSite.title")}</h1>
        <EmptyState icon="preview" title={t("fullScreen.noSite.title")}>
          <p>{t("fullScreen.noSite.text")}</p>
          <p>
            <Link to="/">{t("notFound.home")}</Link>
          </p>
        </EmptyState>
      </main>
    );
  }
  return <FullScreen key={`${search.site}|${search.layer ?? ""}`} search={search} site={search.site} template={template} channel={channel} />;
}

/** What the page's editor session tells the view: the fields the page may edit, its edits, and what to show. */
interface PageEditing {
  entry: string;
  fields: PageFields;
  onEdit: (edit: PageEdit, active: boolean) => void;
  endEdit: () => void;
  title: string;
  editing: string | null;
  state: SaveState | null;
}

function FullScreen({ search, site, template, channel }: { search: FullScreenSearch; site: string; template: string; channel: PreviewChannel }) {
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
  const [page, setPage] = useState<PageEditing | null>(null);
  const pageRef = useRef(page);
  pageRef.current = page;
  // A region clicked in the frame: offered as Edit {title} (it opens the editor at that field).
  const [offer, setOffer] = useState<FocusRequest | null>(null);

  // The address follows the frame: a page the person went to (or the site took the frame to) replaces `path`.
  const searchRef = useRef(search);
  searchRef.current = search;
  const replaceSearch = useCallback((patch: FullScreenSearch) => void navigate({ to: "/preview", search: { ...searchRef.current, ...patch }, replace: true }), [navigate]);
  const pathRef = useRef(path);
  pathRef.current = path;
  const frame = usePreviewFrame({
    channel,
    template,
    site,
    changeset,
    linkLocale,
    start: path,
    onFocus: setOffer,
    onShowing: (shown) => {
      setOffer(null);
      if (!samePath(shown, pathRef.current)) replaceSearch({ path: shown });
    },
    fields: page?.fields ?? null,
    onEdit: (edit, active) => pageRef.current?.onEdit(edit, active),
    onPageLoad: () => pageRef.current?.endEdit(),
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
  const target: EditorTarget | null = shownEntry && type ? { entry: shownEntry.id, locale: type.localized ? (shownEntry.locale ?? placeLocale) : null, changeset } : null;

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
  useDocumentTitle(title ? t("fullScreen.heading", { title }) : t("preview.title"));
  const editAt = (to: { entry: string; locale: string | null; field?: string }) =>
    void navigate({ to: "/entries/$id", params: { id: to.entry }, search: { ...(to.locale ? { locale: to.locale } : {}), ...(changeset ? { changeset } : {}), ...(to.field ? { field: to.field } : {}) } });
  const offerTitle = offer === null ? null : offer.entry === entryId ? title : (other.data?.sys.title ?? null);
  const exit = () => {
    if (search.from) void navigate({ href: search.from });
    else void navigate({ to: "/" });
  };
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
        other={offer !== null && offerTitle !== null ? { title: offerTitle, onPress: () => editAt({ entry: offer.entry, locale: offer.locale, field: offer.path }) } : null}
        editing={page?.editing ?? null}
        saving={saving}
        onOpenTab={frame.secret && frame.src ? frame.openInTab : null}
        onExit={exit}
        folded={folded}
        onFold={(next) => {
          setFolded(next);
          writeFolded(next);
        }}
      />
      {body}
      {target && type && shownEntry ? <PageSession key={`${target.entry}|${target.locale ?? ""}|${changeset ?? ""}`} initial={shownEntry} type={type} model={model} target={target} channel={channel} onChange={setPage} /> : null}
    </main>
  );
}

/** A stable callback that always runs the latest `fn`. */
function useLatest<A extends unknown[]>(fn: (...args: A) => void): (...args: A) => void {
  const ref = useRef(fn);
  useLayoutEffect(() => {
    ref.current = fn;
  });
  return useCallback((...args: A) => ref.current(...args), []);
}

/**
 * The page's entry in an editor session without a form: it takes edits from the page through `set` and autosaves them
 * as patches, as the editor does (leases, history and conflicts the core's), and says what the bar shows. The lease is
 * taken once the person edits on the page (walking the site leases nothing); someone else's lease, no permission or
 * grant limits leave the page with nothing to edit. Draws nothing.
 */
function PageSession({ initial, type, model, target, channel, onChange }: { initial: Entry; type: TypeDef; model: FormModel; target: EditorTarget; channel: PreviewChannel; onChange: (page: PageEditing | null) => void }) {
  const { t } = useI18n();
  const { api, session: auth } = useApp();
  const access = useAccess();
  const me = useSessionInfo();
  const adminClient = useAdminClient();
  const [session] = useState(() => new EditorSession(api, target, initial, sessionOptions(model, type)));
  useSyncExternalStore(session.subscribe, session.getVersion, session.getVersion);
  const rights = rightsFor(access.data, session.sys.site, type.key, session.sys.rights);
  const canWrite = mayRun(access.data, "entries.update") && writes(rights);
  const [edited, setEdited] = useState(false);
  const release = useCallback((tgt: EditorTarget) => releaseLeaseOnExit(auth, tgt), [auth]);
  const lease = useLease(api, canWrite && edited ? target : null, release);
  // Someone else editing this part (their lease, as the entry was read): the page takes no edits, as the form would be read-only.
  const othersHold = (session.sys.leases ?? []).some((l) => !(l.actor.id === me?.user.id && !throughAgent(l.actor, adminClient)) && (l.locale === null || l.locale === target.locale) && (l.layer ?? null) === target.changeset);
  const readOnly = !canWrite || (edited ? lease.status === "other" || lease.status === "takenOver" : othersHold);
  useEffect(() => session.setReadOnly(readOnly), [session, readOnly]);
  useEffect(
    () => () => {
      void session.flush().finally(() => session.dispose());
    },
    [session],
  );
  useEffect(() => {
    const onHide = () => {
      if (document.visibilityState === "hidden") void session.flush();
    };
    document.addEventListener("visibilitychange", onHide);
    return () => document.removeEventListener("visibilitychange", onHide);
  }, [session]);
  const pageLocale = type.localized ? target.locale : null;
  const ctx = useFormValue({
    session,
    model,
    type,
    target,
    readOnly,
    announce: () => undefined,
    patchPage: (path, previous, value) => channel.patch({ entry: target.entry, locale: pageLocale, path, previous, value }),
    syncPage: (path, value) => channel.sync({ entry: target.entry, locale: pageLocale, path, value }),
  });
  const [editing, setEditing] = useState<string | null>(null);
  const { fields, onEdit, endEdit } = usePageEdits({
    session,
    model,
    type,
    target,
    readOnly,
    readOnlyFields: ctx.readOnlyFields,
    set: (path, value) => ctx.set(path, value),
    channel,
    onStart: (field) => {
      setEdited(true);
      setEditing(field.label);
    },
    onEnd: () => setEditing(null),
  });
  const typed = titleOf(type, session.values);
  const title = typed !== null && typed.trim().length > 0 ? typed : (session.sys.title ?? t("entry.untitled"));
  const report = useLatest(onChange);
  const state = edited ? session.state : null;
  useEffect(() => {
    report({ entry: target.entry, fields, onEdit, endEdit, title, editing, state });
  }, [report, target.entry, fields, onEdit, endEdit, title, editing, state]);
  useEffect(() => () => report(null), [report]);
  return null;
}
