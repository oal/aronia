// The entry editor (docs/spec/13-admin.md#the-entry-editor): an entry's form in one locale and one layer (the shared
// draft, or a changeset's drafts with `?changeset=`, which follows the working-in switch), generated from the model;
// autosave as patches; the core's problems on their fields and in the problems panel; the edit lease and who else has
// the entry open; the locale switcher with Add locale, translation mode, the history with Restore, Discard, and the
// conflict markers publishes left, and the preview pane beside the form (M13-B: focus and highlight between the form
// and the site's `editable()` regions), and since M15-A Publish (the shared draft's, or in a changeset the changeset's,
// each after a dry run; Request review where publishing needs approval). The editor's frame (`EditorLayout`: the
// arrangement, the header and inspector slots, the preview canvas) outlives the entry: switching to another entry (a
// page navigated to in the preview, which the editor follows) keeps the preview's frame where it is, and the previous
// form stays until the next entry is read. This page holds no rule.
import { keepPreviousData, useQuery, useQueryClient } from "@tanstack/react-query";
import { Link, useNavigate } from "@tanstack/react-router";
import { createContext, useCallback, useContext, useEffect, useLayoutEffect, useMemo, useRef, useState, useSyncExternalStore, type ReactNode, type RefObject } from "react";
import { createPortal, flushSync } from "react-dom";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import { isAroniaError, type ProblemError } from "@aronia-cms/client";
import { useApp, useAccess, useAdminClient, useAnyPreview, useHasPreview, useSessionInfo, useWorkingIn, useSite, usePreviewTemplate, mayRun, throughAgent } from "../app.js";
import { Icon } from "../components/icons.js";
import { CyclePages } from "../components/CyclePages.js";
import { Loading, ProblemNotice } from "../components/Problem.js";
import { Button, EntryStatusBadge, Notice, RelativeTime, SelectField } from "../components/ui.js";
import { useBreadcrumbs, useFoldedRail } from "../components/frame.js";
import { useWorkingState } from "../components/WorkingIn.js";
import { isMac } from "../components/CommandPalette.js";
import { EntryActionDialog, type EntryAction } from "../pages/content/EntryActions.js";
import { useDocumentTitle, useI18n } from "../i18n/i18n.js";
import { actorName } from "../model/review.js";
import { isObject, topField, type JsonObject } from "../model/diff.js";
import { fieldLabel, readForm, typeLabel, type FormModel, type TypeDef } from "../model/form.js";
import { cyclePages, errorText, explainProblem, releaseLeaseOnExit, type CyclePage, type PreviewPlace } from "../api.js";
import type { EditorSearch } from "./search.js";
import { getAt, topOf } from "../model/patch.js";
import { pointerToPath } from "../model/problems.js";
import { titleOf } from "../model/title.js";
import { FormContext, type ChangedFields, type TranslationView } from "./context.js";
import { EditorHeader, type HeaderAction } from "./EditorHeader.js";
import { DiscardDialog } from "./Discard.js";
import { UnsavedNotice, useLeaveCheck, WaitingNotice } from "./leave.js";
import { FormSections, idFor } from "./Form.js";
import { HistoryDrawer } from "./History.js";
import { holderName, othersLeases, useLease, type Lease } from "./lease.js";
import { AddLocaleDialog, LocaleSwitcher, useLocaleStatuses, useSiteLocales, type LocaleStatus } from "./locales.js";
import { MarkersNotice } from "./markers.js";
import { REVEAL_EVENT } from "./lists.js";
import { parentPath, PreviewChannel, previewOrigin, type FocusRequest, type PageEdit, type PageFields } from "./preview/link.js";
import { usePageEdits } from "./preview/pageEdits.js";
import { CANVAS_QUERY, editorArrangement, readWriteChoice, storeWriteChoice, tabIds, TabBar, useMediaQuery, type Arrangement, type TabItem, type WriteChoice } from "./preview/layout.js";
import { opensInWriteMode } from "../model/writeMode.js";
import { WriteDocument } from "./write/WriteDocument.js";
import { PreviewPane, usePreviewPages } from "./preview/PreviewPane.js";
import { handedOver, partKey, received, waitingFor } from "./handOver.js";
import { EditorSession, REFRESH_MS, type Entry, type EditorTarget, type SaveState } from "./session.js";
import { editorRegistry, sessionOptions, useFormValue, type PlacedProblem } from "./useFormValue.js";
import { WhereUsedPanel } from "./WhereUsed.js";
import { VisibilityPanel } from "./VisibilityPanel.js";
import { PublishEntryDialog, publishesDirectly } from "./PublishEntry.js";
import { rightsFor, writes } from "../model/rights.js";
import { siteLabelOf } from "../model/site.js";
import { focusTarget } from "./focusTarget.js";
import { PublishChangesetDialog } from "../pages/changeset/PublishChangeset.js";
import { rememberRecent } from "../model/recent.js";
import { builtInLabel } from "../components/fieldLabels.js";
import { useAssistantLink } from "../assistant/AssistantProvider.js";
import type { PointedSession } from "../assistant/pointing.js";

/** The page: reads the model and the entry, then opens the form for its locale and layer. */
export function EntryEditorPage({ id, search }: { id: string; search: EditorSearch }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const queries = useQueryClient();
  const navigate = useNavigate();
  const working = useWorkingIn();
  const schema = useQuery({ queryKey: ["schema"], queryFn: () => api.call("schema.get"), staleTime: 5 * 60_000 });
  const model = useMemo(() => readForm(schema.data?.manifest, i18n.lang), [schema.data, i18n.lang]);
  const changeset = search.changeset ?? null;
  // The address and the working-in switch agree: opening an entry while the tab works in a changeset opens it there; a
  // link into a changeset (a review's) makes the tab work in it; switching in the header moves the form.
  const seen = useRef<{ url: string | null; working: string | null } | null>(null);
  useEffect(() => {
    const before = seen.current;
    seen.current = { url: changeset, working: working.changeset };
    const go = (to: string | null) =>
      void navigate({ to: "/entries/$id", params: { id }, search: { ...(search.locale ? { locale: search.locale } : {}), ...(to ? { changeset: to } : {}) }, replace: true });
    // The address leading: the open form already let it go (navigating asks it first), so the tab follows unasked. The
    // switch leading: it asked the open form before it switched (`useWorkingIn().guard`), so the form follows.
    if (before === null) {
      if (changeset !== null && changeset !== working.changeset) working.follow(changeset);
      else if (changeset === null && working.changeset !== null) go(working.changeset);
    } else if (before.working !== working.changeset && working.changeset !== changeset) go(working.changeset);
    else if (before.url !== changeset && changeset !== working.changeset) working.follow(changeset);
  }, [changeset, working, navigate, id, search.locale]);
  // A changeset the tab came to without choosing it here (restored, or this address) is read before the form opens in
  // it: a finished one sends the tab back to the shared draft (`useWorkingIn().checking`).
  const settled = changeset === working.changeset && !working.checking;
  const entry = useQuery({
    queryKey: ["editor", id, search.locale ?? null, changeset],
    queryFn: () => api.call("entries.get", { entry: id, locale: search.locale ?? null, changeset }),
    enabled: settled,
    staleTime: Number.POSITIVE_INFINITY,
    refetchOnWindowFocus: false,
    gcTime: 0,
  });
  const [generation, setGeneration] = useState(0);
  // After a discard: the draft as it is now, in a new form (what the old one held is gone with the draft).
  const reload = useCallback(async () => {
    try {
      await api.call("entries.get", { entry: id, locale: search.locale ?? null, changeset });
    } catch {
      // The variant went with its draft: open the entry in the language it has.
      void navigate({ to: "/entries/$id", params: { id }, search: changeset ? { changeset } : {}, replace: true });
      return;
    }
    await queries.invalidateQueries({ queryKey: ["editor", id] });
    setGeneration((g) => g + 1);
  }, [api, queries, navigate, id, search.locale, changeset]);
  useDocumentTitle(entry.data?.sys.title ?? (entry.isPending ? null : t("editor.title")));
  // The palette's Recent group: the entries this person opened last in this browser, each in its layer.
  const opened = entry.data;
  const userId = useSessionInfo()?.user.id ?? null;
  useEffect(() => {
    if (opened) rememberRecent(userId, { id: opened.id, title: opened.sys.title, type: opened.type, locale: search.locale ?? null, changeset });
  }, [opened, search.locale, changeset, userId]);
  // The form last opened: kept on screen (its frame and preview with it) while the next entry is read.
  const last = useRef<ShownEntry | null>(null);
  const loaded = settled && !schema.isPending && !entry.isPending && !entry.isFetching;
  if (schema.isError) return <ProblemNotice error={schema.error} />;
  if (entry.isError) {
    return (
      <div className="page-stack">
        {waitingFor(id, null).map((form) => (
          <WaitingNotice key={partKey(form.session.target)} form={form} />
        ))}
        <ProblemNotice error={entry.error} />
        <p>
          <Link to="/">{t("notFound.home")}</Link>
        </p>
      </div>
    );
  }
  let shown = last.current;
  if (loaded) {
    const type = model.types.get(entry.data.type);
    if (!type) return <ProblemNotice error={new Error(t("editor.unknownType", { type: entry.data.type }))} />;
    const locale = type.localized ? (entry.data.locale ?? search.locale ?? null) : null;
    const target: EditorTarget = { entry: entry.data.id, locale, changeset };
    shown = { key: `${target.entry}|${locale ?? ""}|${changeset ?? ""}|${generation}`, initial: entry.data, type, target, focusField: search.field ?? null, locale: search.locale ?? null };
    last.current = shown;
  }
  if (shown === null) return <Loading label={t("common.loading")} />;
  return (
    <>
      {loaded
        ? waitingFor(shown.target.entry, shown.target).map((form) => <WaitingNotice key={partKey(form.session.target)} form={form} />)
        : null}
      <EditorLayout pending={!loaded} editorKey={shown.key}>
        <Editor key={shown.key} initial={shown.initial} type={shown.type} model={model} target={shown.target} focusField={shown.focusField} openedIn={shown.locale} onReload={reload} />
      </EditorLayout>
    </>
  );
}

/** The entry the editor shows (the last one read, while the next is). */
interface ShownEntry {
  key: string;
  initial: Entry;
  type: TypeDef;
  target: EditorTarget;
  focusField: string | null;
  /** The locale the address names: for an entry without locales, the one it was opened from (a page in the preview). */
  locale: string | null;
}

/** What the form tells the frame around it: its arrangement, translation mode and what the preview shows. */
interface EditorChrome {
  /** Null while it can't tell yet (the pages that use an entry without a page of its own are being read): kept. */
  layout: Arrangement | null;
  translating: boolean;
  pane: PaneSpec | null;
  /** The write arrangement's side column: closed, or open on the preview or on one of the entry's panels. */
  side?: SideState;
}

/** What the write arrangement's side column shows (its preview tab is the canvas itself). */
export type SideState = "closed" | "preview" | "panel";

/** The preview pane's part that is the form's: what it previews, and what a region clicked or a page followed does. */
interface PaneSpec {
  site: string;
  /** The site's preview address (sites.list), with `{token}`. */
  template: string;
  target: EditorTarget;
  usesLocale: string | null;
  model: FormModel;
  routed: boolean;
  url: string | null;
  title: string;
  onFocus: (focus: FocusRequest) => void;
  onFollow: (place: PreviewPlace) => void;
  /** The form's fields the page may edit in place (M17-C), and what an edit from the page does. */
  fields: PageFields | null;
  onEdit: (edit: PageEdit, active: boolean) => void;
  /** The pane's page loaded again, or its frame went away: an edit open on the page ends there. */
  onPageLoad: () => void;
  /** The form's values, for what the person points at for the assistant when it is this entry (M22-C). */
  pointValues: (entry: string, locale: string | null) => PointedSession | null;
}

function samePane(a: PaneSpec | null, b: PaneSpec | null): boolean {
  if (a === null || b === null) return a === b;
  return (
    a.site === b.site &&
    a.template === b.template &&
    a.target.entry === b.target.entry &&
    a.target.locale === b.target.locale &&
    a.target.changeset === b.target.changeset &&
    a.usesLocale === b.usesLocale &&
    a.model === b.model &&
    a.routed === b.routed &&
    a.url === b.url &&
    a.title === b.title &&
    a.onFocus === b.onFocus &&
    a.onFollow === b.onFollow &&
    a.fields === b.fields &&
    a.onEdit === b.onEdit &&
    a.onPageLoad === b.onPageLoad &&
    a.pointValues === b.pointValues
  );
}

/** The frame around the form, which outlives it: its slots, the preview's channel and sheet, and the announcer. */
interface EditorFrame {
  header: HTMLElement;
  inspector: HTMLElement;
  /** The write arrangement's side column, for its tabs and the entry's panels (the preview is the canvas below it). */
  side: HTMLElement;
  channel: PreviewChannel | null;
  /** The arrangement in effect. */
  layout: Arrangement;
  /** The next entry is being read: the form shows that instead of its fields. */
  pending: boolean;
  sheetOpen: boolean;
  openSheet: () => void;
  closeSheet: (returnFocus: boolean) => void;
  previewButton: RefObject<HTMLButtonElement | null>;
  announce: (message: string) => void;
  setChrome: (chrome: EditorChrome) => void;
}

const EditorFrameContext = createContext<EditorFrame | null>(null);

function useEditorFrame(): EditorFrame {
  const frame = useContext(EditorFrameContext);
  if (frame === null) throw new Error("The editor needs its EditorLayout.");
  return frame;
}

/**
 * The editor's frame (docs/spec/13-admin.md#layout): the `.editor` element with its arrangement, a slot for the header
 * and the inspector (the form renders into them through portals), the preview canvas with its pane, the sheet's scrim
 * and the announcer. Not keyed by the entry, so switching entries keeps the preview's iframe in place (a moved or
 * remounted iframe loads its page again).
 */
function EditorLayout({ pending, editorKey, children }: { pending: boolean; editorKey: string; children: ReactNode }) {
  const { t } = useI18n();
  const [chrome, setChromeState] = useState<{ layout: Arrangement; translating: boolean; pane: PaneSpec | null; side: SideState }>({ layout: "plain", translating: false, pane: null, side: "preview" });
  // One channel for the frame's life, whatever site it shows: the pane gives it each frame's origin (its site's preview
  // address), so an entry of another site, or another locale's host, keeps the frame's state (pointing, the fields).
  const channel = useMemo(() => new PreviewChannel(), []);
  const setChrome = useCallback((next: EditorChrome) => {
    setChromeState((before) => {
      const layout = next.layout ?? before.layout;
      const side = next.side ?? before.side;
      if (layout === before.layout && next.translating === before.translating && side === before.side && samePane(before.pane, next.pane)) return before;
      return { layout, translating: next.translating, pane: next.pane, side };
    });
  }, []);
  const layout = chrome.layout;
  const sheet = layout === "narrow";
  const write = layout === "write";
  // In the write arrangement the preview is one of the side column's tabs: drawn while that column shows it.
  const sidePreview = write && chrome.side === "preview";
  useFoldedRail(layout === "canvas" || write);
  // The narrow arrangement's preview sheet: the pane is made the first time it shows, then kept (closed, it is hidden,
  // so the site isn't loaded again each time it opens). Following a page in it keeps it open on that page.
  const [sheetOpen, setSheetOpen] = useState(false);
  const [paneMade, setPaneMade] = useState(false);
  useEffect(() => {
    if (layout === "canvas" || sidePreview || sheetOpen) setPaneMade(true);
    if (layout !== "narrow") setSheetOpen(false);
  }, [layout, sidePreview, sheetOpen]);
  const previewButton = useRef<HTMLButtonElement>(null);
  const canvasRef = useRef<HTMLDivElement>(null);
  // Widened past the sheet's width with focus in it (on its close button, which goes): focus to the Fields tab (the
  // write arrangement's: its side column's tab shown) rather than the page's body.
  const lastLayout = useRef(layout);
  useEffect(() => {
    const before = lastLayout.current;
    lastLayout.current = layout;
    if (before !== "narrow" || layout === "narrow") return;
    const frame = requestAnimationFrame(() => {
      const active = document.activeElement;
      if (active === null || active === document.body || canvasRef.current?.contains(active)) {
        const target = layout === "write" ? document.querySelector<HTMLElement>('.editor-side [role="tab"][aria-selected="true"]') : document.getElementById(tabIds("editor-inspector", "fields").tab);
        target?.focus();
      }
    });
    return () => cancelAnimationFrame(frame);
  }, [layout]);
  const closeSheet = useCallback((returnFocus: boolean) => {
    setSheetOpen(false);
    // Back to Preview once the page behind the sheet takes focus again (no longer inert).
    const back = (tries: number) => {
      const button = previewButton.current;
      button?.focus();
      if (button && document.activeElement !== button && tries > 0) requestAnimationFrame(() => back(tries - 1));
    };
    if (returnFocus) requestAnimationFrame(() => back(30));
  }, []);
  const openSheet = useCallback(() => setSheetOpen(true), []);
  useSheet(sheet && sheetOpen, canvasRef, () => closeSheet(true));

  const [announcement, setAnnouncement] = useState("");
  const announce = useCallback((message: string) => {
    setAnnouncement("");
    requestAnimationFrame(() => setAnnouncement(message));
  }, []);

  const [header, setHeader] = useState<HTMLElement | null>(null);
  const [inspector, setInspector] = useState<HTMLElement | null>(null);
  const [side, setSide] = useState<HTMLElement | null>(null);
  // Another entry's form replaced the last one: focus that was in the old form (gone with it) goes to the new title,
  // rather than the page's body. Focus elsewhere (the preview's frame, where the person navigated) stays.
  const lastKey = useRef(editorKey);
  useLayoutEffect(() => {
    if (lastKey.current === editorKey) return;
    lastKey.current = editorKey;
    const active = document.activeElement;
    if (active !== null && active !== document.body) return;
    const heading = header?.querySelector<HTMLElement>("h1");
    if (!heading || heading.closest("[inert]")) return;
    if (!heading.hasAttribute("tabindex")) heading.setAttribute("tabindex", "-1");
    heading.focus();
  }, [editorKey, header]);

  const value = useMemo(
    (): EditorFrame | null =>
      header && inspector && side ? { header, inspector, side, channel, layout, pending, sheetOpen, openSheet, closeSheet, previewButton, announce, setChrome } : null,
    [header, inspector, side, channel, layout, pending, sheetOpen, openSheet, closeSheet, announce, setChrome],
  );
  const pane = chrome.pane;
  const showPane = pane !== null && channel !== null && layout !== "plain";
  return (
    <>
      <div
        className={`editor editor-${layout}${chrome.translating ? " editor-translating" : ""}`}
        data-testid="entry-editor"
        data-layout={layout}
        data-sheet={sheet ? (sheetOpen ? "open" : "closed") : undefined}
        data-side={write ? chrome.side : undefined}
      >
        <div className="editor-slot" ref={setHeader} />
        <div className="editor-body">
          <div className="editor-inspector" data-testid="editor-inspector" aria-busy={pending ? true : undefined} ref={setInspector} />
          {/* Before the canvas, always there: the write arrangement's side column fills it, the others leave it empty. */}
          <div className="editor-side" data-testid="editor-side" hidden={!write || chrome.side === "closed"} ref={setSide} />
          {showPane ? (
            <div
              ref={canvasRef}
              className="editor-canvas"
              data-testid="editor-canvas"
              hidden={(sheet && !sheetOpen) || (write && !sidePreview)}
              {...(sheet && sheetOpen ? { role: "dialog", "aria-modal": true, "aria-labelledby": "editor-preview-heading" } : {})}
              {...(write ? { role: "tabpanel", id: tabIds("editor-side", "preview").panel, "aria-labelledby": tabIds("editor-side", "preview").tab } : {})}
            >
              {paneMade || layout === "canvas" || sidePreview ? (
                <PreviewPane
                  channel={channel}
                  template={pane.template}
                  site={pane.site}
                  target={pane.target}
                  usesLocale={pane.usesLocale}
                  model={pane.model}
                  routed={pane.routed}
                  url={pane.url}
                  title={pane.title}
                  onFocus={pane.onFocus}
                  onFollow={pane.onFollow}
                  fields={pane.fields}
                  onEdit={pane.onEdit}
                  onPageLoad={pane.onPageLoad}
                  pointValues={pane.pointValues}
                  visible={!(sheet && !sheetOpen) && !(write && !sidePreview)}
                  headingId="editor-preview-heading"
                  end={sheet ? <Button size="sm" variant="quiet" icon="close" aria-label={t("preview.close")} onPress={() => closeSheet(true)} data-testid="preview-close" /> : null}
                />
              ) : null}
            </div>
          ) : null}
        </div>
        {sheet && sheetOpen ? <div className="editor-scrim" aria-hidden="true" onClick={() => closeSheet(true)} /> : null}
        <div className="visually-hidden" role="status" aria-live="polite" data-testid="announcer">
          {announcement}
        </div>
      </div>
      {value ? <EditorFrameContext.Provider value={value}>{children}</EditorFrameContext.Provider> : null}
    </>
  );
}

/** A problem about the entry as a whole, when its validation problem names no field. */
export interface EntryProblem {
  /** The problem's reason when it has one, else its code; never a field error code. */
  code: string;
  title: string;
  message: string;
  hint: string | null;
  /** The pages of a loop this page is in (`treeCycle`). */
  pages?: readonly CyclePage[];
}

/** The part of a found problem that locates it in the form. */
interface FoundProblemBase {
  /** The form path in this locale, or null when the problem names no field here. */
  path: string | null;
  /** The top field (for a problem in another locale). */
  field: string | null;
  locale: string | null;
}

/** Problems a check found, for this entry: a field error, or a problem about the entry as a whole. */
export type FoundProblem =
  | (FoundProblemBase & { error: ProblemError; notice?: undefined })
  | (FoundProblemBase & { error?: undefined; notice: EntryProblem });

export type Check =
  | { state: "idle" }
  | { state: "running" }
  | { state: "done"; problems: FoundProblem[]; other: unknown; elsewhere?: { changeset: string; count: number } | null };

export function SaveIndicator({ state, savedAt, onRetry }: { state: SaveState; savedAt: string | null; onRetry: () => void }) {
  const { t } = useI18n();
  return (
    <span className={`save-state save-state-${state}`} data-testid="save-state" data-state={state}>
      {state === "saving" ? (
        <span>{t("editor.save.saving")}</span>
      ) : state === "attention" ? (
        <>
          <Icon name="alert" />
          <span>{t("editor.save.attention")}</span>
        </>
      ) : state === "unsaved" ? (
        <>
          <Icon name="alert" />
          <span>{t("editor.save.unsaved")}</span>
          <Button size="sm" onPress={onRetry}>
            {t("editor.save.retry")}
          </Button>
        </>
      ) : (
        <>
          <Icon name="check" />
          <span>{savedAt ? t("editor.save.savedAt", { time: new Date(savedAt).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" }) }) : t("editor.save.saved")}</span>
        </>
      )}
    </span>
  );
}

const TRANSLATION_KEY = "aronia:translation";

/**
 * The inspector's tabs: the form (or write mode's document), what the last check found, and the entry's details. In the
 * write arrangement the document isn't a tab: the side column's tabs are the preview and the same two panels.
 */
type InspectorTab = "fields" | "preview" | "problems" | "details";

function readStored(key: string): string | null {
  try {
    return sessionStorage.getItem(key);
  } catch {
    return null;
  }
}

function writeStored(key: string, value: string | null): void {
  try {
    if (value === null) sessionStorage.removeItem(key);
    else sessionStorage.setItem(key, value);
  } catch {
    // Without storage, the choice lasts as long as the form.
  }
}

/**
 * Translation mode's other locale by default: the site's default locale when it isn't this one, else the one the
 * person came from, else the first other variant.
 */
function defaultCompare(current: string | null, existing: readonly string[], defaultLocale: string | null, previous: string | null): string | null {
  const others = existing.filter((l) => l !== current);
  if (defaultLocale && others.includes(defaultLocale)) return defaultLocale;
  if (previous && others.includes(previous)) return previous;
  return others[0] ?? null;
}

function Editor({
  initial,
  type,
  model,
  target,
  focusField,
  openedIn,
  onReload,
}: {
  initial: Entry;
  type: TypeDef;
  model: FormModel;
  target: EditorTarget;
  focusField: string | null;
  /** The locale the address names, which an entry without locales keeps only for the pages it is shown on. */
  openedIn: string | null;
  onReload: () => Promise<void>;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api, session: auth } = useApp();
  const queries = useQueryClient();
  const access = useAccess();
  const me = useSessionInfo();
  const adminClient = useAdminClient();
  const navigate = useNavigate();
  const working = useWorkingIn();
  const frame = useEditorFrame();
  const { channel, announce, sheetOpen, closeSheet, setChrome } = frame;
  // A session the full-screen preview handed over (an edit on the page that couldn't be saved) goes on here, with what
  // was typed held or in conflict as it was, over the draft as it is now.
  const [session] = useState(() => handedOver(target) ?? new EditorSession(api, target, initial, sessionOptions(model, type)));
  useSyncExternalStore(session.subscribe, session.getVersion, session.getVersion);
  useEffect(() => {
    if (received(session)) session.refreshed(initial);
    // Once, as the form opens.
  }, [session]);
  const release = useCallback((tgt: EditorTarget) => releaseLeaseOnExit(auth, tgt), [auth]);
  // What the actor may do with this entry where the layer has it: the core's answer under grant limits, else access.mine's.
  const rights = rightsFor(access.data, session.sys.site, type.key, session.sys.rights);
  const mayUpdate = mayRun(access.data, "entries.update");
  // Outside the actor's grant limits (a subtree, types, locales, own entries): read-only, saying why.
  const outsideLimits = mayUpdate && !writes(rights);
  const canWrite = mayUpdate && !outsideLimits;
  // A lease only for a form that can write: one held by a reader would hold back those who write.
  const lease = useLease(api, canWrite ? target : null, release);
  const readOnly = !canWrite || lease.status === "other" || lease.status === "takenOver";
  const [check, setCheck] = useState<Check>({ state: "idle" });
  const [checkpointOpen, setCheckpointOpen] = useState(false);
  const [historyOpen, setHistoryOpen] = useState(false);
  const [discardOpen, setDiscardOpen] = useState(false);
  const [adding, setAdding] = useState<string | null>(null);
  const [publishing, setPublishing] = useState(false);
  // A review request that moved the shared draft into a changeset and then stopped (its review not sent, the dialog
  // closed): the form shows the shared draft, which no longer has that work, so a notice links to where it is.
  const [movedTo, setMovedTo] = useState<{ id: string; title: string } | null>(null);
  useEffect(() => setMovedTo(null), [target.entry, target.changeset]);
  const { site: chosenSite, scope, sites } = useSite();
  const anyPreview = useAnyPreview();
  const hasPreview = useHasPreview();

  useEffect(() => session.setReadOnly(readOnly), [session, readOnly]);
  useEffect(
    () => () => {
      void session.flush().finally(() => session.dispose());
    },
    [session],
  );

  // Written at once when the tab is hidden (switching away, closing): the timer may not get its second.
  useEffect(() => {
    const onHide = () => {
      if (document.visibilityState === "hidden") void session.flush();
    };
    document.addEventListener("visibilitychange", onHide);
    return () => document.removeEventListener("visibilitychange", onHide);
  }, [session]);

  // Read again now and then: another editor's saved changes show (an answer older than what the form has is ignored).
  const reread = useCallback(() => session.reread(), [session]);
  useEffect(() => {
    const timer = setInterval(() => {
      if (document.visibilityState === "hidden" || session.dirty) return;
      void reread();
    }, REFRESH_MS);
    return () => clearInterval(timer);
  }, [session, reread]);
  // The assistant (M22): the form's entry goes into each turn's context, and its writes to this entry at this layer make
  // the form read the draft again (what is typed is kept and rebased, as for a colleague's changes).
  useAssistantLink({ entry: target.entry, type: type.key, locale: target.locale, changeset: target.changeset }, () => void reread());
  // Taking over (or back): the other person may have written meanwhile, so the form reads the draft again first.
  const takeOver = useCallback(() => lease.takeOver().then(reread), [lease, reread]);

  // A write refused because the changeset no longer takes edits: the banner says so, with the way back.
  const { noteClosed } = working;
  const closedRefusal = target.changeset !== null && session.heldAt().some((h) => h.refusal.reason === "changesetNotOpen");
  useEffect(() => {
    if (closedRefusal && target.changeset) {
      noteClosed(target.changeset);
      void queries.invalidateQueries({ queryKey: ["changeset", target.changeset] });
    }
  }, [closedRefusal, target.changeset, noteClosed, queries]);

  const leaving = useLeaveCheck(session, target, model, type, frame.pending);

  const values = session.values;
  const sys = session.sys;
  // The title as the fields give it while typing (the core's rule, `titleOf`); the entry's own otherwise, which names an
  // asset nobody described by its file.
  const typedTitle = titleOf(type, values);
  const liveTitle = typedTitle !== null && typedTitle.trim().length > 0 ? typedTitle : sys.title;

  // Locales: the site's, each variant's status in this layer; the one the person came from (translation mode's default).
  const { locales: siteLocales, defaultLocale } = useSiteLocales(sys);
  const statuses = useLocaleStatuses(target, sys, type.localized ? siteLocales : []);
  const existing = type.localized ? (sys.locales ?? []) : [];
  const previousKey = `aronia:locale:${target.entry}`;
  const [previous] = useState(() => readStored(previousKey));
  useEffect(() => writeStored(previousKey, target.locale), [previousKey, target.locale]);
  const [translating, setTranslating] = useState(() => type.localized && readStored(TRANSLATION_KEY) !== null);
  const [compareWith, setCompareWith] = useState<string | null>(() => {
    const stored = readStored(TRANSLATION_KEY);
    return stored && stored !== target.locale && existing.includes(stored) ? stored : defaultCompare(target.locale, existing, defaultLocale, previous);
  });
  const compare = compareWith && existing.includes(compareWith) && compareWith !== target.locale ? compareWith : defaultCompare(target.locale, existing, defaultLocale, previous);
  useEffect(() => writeStored(TRANSLATION_KEY, translating && compare ? compare : null), [translating, compare]);
  const other = useQuery({
    queryKey: ["editor-other", target.entry, compare, target.changeset],
    enabled: translating && compare !== null,
    queryFn: () => api.call("entries.get", { entry: target.entry, locale: compare, changeset: target.changeset }),
    refetchInterval: REFRESH_MS,
  });
  const translation = useMemo((): TranslationView | null => {
    if (!translating || compare === null) return null;
    const fields: JsonObject = isObject(other.data?.fields) ? other.data.fields : {};
    return { locale: compare, language: i18n.languageName(compare), loading: other.isPending, valueAt: (path) => getAt(fields, path, session.buffer.shape) };
  }, [translating, compare, other.data, other.isPending, i18n, session]);

  // What the last check found in this locale, on its fields.
  const checked = useMemo(
    (): PlacedProblem[] =>
      check.state === "done"
        ? check.problems.flatMap((p) =>
            p.error && p.path !== null && (p.locale === null || p.locale === target.locale)
              ? [{ path: p.path, warning: { code: p.error.code, path: p.error.pointer, message: errorText(p.error, i18n) } }]
              : [],
          )
        : [],
    [check, target.locale, i18n],
  );
  // The field the pane's page is editing in place (M17-C): its row is marked while the page has it.
  const [onPage, setOnPage] = useState<string | null>(null);
  const pageLocale = type.localized ? target.locale : null;
  const ctx = useFormValue({
    onPage,
    session,
    model,
    type,
    target,
    readOnly,
    announce,
    translation,
    checked,
    sharedHint: target.locale !== null && defaultLocale !== null && target.locale !== defaultLocale,
    // The page in the pane follows a plain text field as the editor types (M17-B): only to an overlay that takes
    // patches (the channel checks), for this entry; an entry without variants names no locale.
    ...(channel
      ? {
          patchPage: (path: string, previous: string, value: string) => channel.patch({ entry: target.entry, locale: pageLocale, path, previous, value }),
          syncPage: (path: string, value: string) => channel.sync({ entry: target.entry, locale: pageLocale, path, value }),
        }
      : {}),
  });

  // The form's fields the pane's page may edit in place (M17-C) and the one edit open there (M17-C2), in
  // `usePageEdits`: an edit from the page sets the field through the form as typing in it does, and its row is marked
  // (and shown, its list item opened, without taking the focus from the page) while the page has it.
  const { fields: pageFields, onEdit: editFromPage, endEdit: endPageEdit } = usePageEdits({
    session,
    model,
    type,
    target,
    readOnly,
    readOnlyFields: ctx.readOnlyFields,
    set: (path, value) => ctx.set(path, value),
    channel,
    onStart: ({ path }) => {
      setOnPage(path);
      document.dispatchEvent(new CustomEvent(REVEAL_EVENT, { detail: path }));
      requestAnimationFrame(() => document.querySelector(`.form-field[data-path="${CSS.escape(path)}"]`)?.scrollIntoView?.({ block: "nearest" }));
    },
    onEnd: () => setOnPage(null),
  });

  // The preview: the main area of the Canvas layout on a wide screen, a sheet over the page otherwise; only with a
  // preview route, a site, the right to make a preview token, and a page to show (the entry's own, or one using it).
  // An entry outside any site (an author, a tag) previews through the pages that use it, on one site: the one the
  // switcher has chosen when its pages use it, else (All sites, or none of its pages there) the first site in sites.list's
  // order whose pages use it and that has a preview address. An entry of a site previews on its own.
  const mayPreview = mayRun(access.data, "preview.createToken") && anyPreview;
  const defaultLocaleOf = (site: string | null) => sites.find((s) => s.id === site)?.defaultLocale ?? null;
  // An entry without locales is shown on pages in the locale it was opened from, else the site's default.
  const firstLocale = openedIn ?? defaultLocaleOf(sys.site ?? chosenSite);
  const { uses, pages: usedOnAll } = usePreviewPages(target, firstLocale, mayPreview && !type.hasRoute);
  const pageSites = sites.map((s) => s.id).filter((id) => usedOnAll.some((p) => p.site === id));
  const previewSite = sys.site ?? (scope !== null && pageSites.includes(scope) ? scope : (pageSites.find(hasPreview) ?? pageSites[0] ?? chosenSite));
  const usesLocale = openedIn ?? defaultLocaleOf(previewSite);
  const usedOn = usedOnAll.filter((p) => p.site === null || p.site === previewSite);
  // The site's preview address (a host per locale: the locale's); a site without one here says so.
  const template = usePreviewTemplate(previewSite, target.locale ?? usesLocale);
  const origin = template ? previewOrigin(template) : null;
  const previewable = template !== null && origin !== null && previewSite !== null && mayRun(access.data, "preview.createToken");
  const noPreviewOn = mayRun(access.data, "preview.createToken") && previewSite !== null && template === null && (type.hasRoute || usedOn.length > 0) ? previewSite : null;
  const wide = useMediaQuery(CANVAS_QUERY);
  // Write mode (a `[WriteMode]` type): Write or Canvas, as the person last chose for the type; never while translating,
  // which compares the form's fields side by side.
  const userId = me?.user.id ?? null;
  const [choice, setChoice] = useState<WriteChoice>(() => readWriteChoice(userId, type.key));
  // The person is known a moment after the form opens: their choice is read again then.
  useEffect(() => setChoice(readWriteChoice(userId, type.key)), [userId, type.key]);
  const writing = opensInWriteMode(type) && !translating && choice === "write";
  const choose = (next: WriteChoice) => {
    setChoice(next);
    storeWriteChoice(userId, type.key, next);
    announce(next === "write" ? t("write.switched.write") : t("write.switched.canvas"));
  };
  // An asset's form keeps the column at any width: its file (the focal point picker) is what it is about, large; the
  // pages that use it are behind Preview. Undecided while the pages that use an entry without a page are read (the
  // frame keeps the arrangement it has, and with it the preview).
  const ownLayout = previewable && !type.hasRoute && uses.isPending ? null : editorArrangement({ preview: previewable && (type.hasRoute || usedOn.length > 0), wide: wide && type.assetKind === null, translating, write: writing });
  // The arrangement in effect (the frame's).
  const layout = frame.layout;
  useBreadcrumbs([type.assetKind === null ? { label: t("nav.content"), to: "/content" } : { label: t("nav.assets"), to: "/assets" }, { label: liveTitle && liveTitle.length > 0 ? liveTitle : t("entry.untitled") }]);
  // Every form opens on Fields (the problems found and the details are the entry's own); the write arrangement's side
  // column on the preview, open.
  const [tab, setTab] = useState<InspectorTab>("fields");
  const [sideOpen, setSideOpen] = useState(true);
  const writeWide = layout === "write";
  // The tab in effect: Fields is the side column's Preview in the write arrangement, and Preview is Fields elsewhere.
  const shownTab: InspectorTab = writeWide ? (tab === "fields" ? "preview" : tab) : tab === "preview" ? "fields" : tab;
  const side: SideState = !sideOpen ? "closed" : shownTab === "preview" ? "preview" : "panel";
  // Shows the form (or the document) before a field in it is focused: a hidden panel's inputs take no focus. The write
  // arrangement's document is always shown.
  const showForm = () => {
    if (!writeWide) flushSync(() => setTab("fields"));
  };
  const showTab = (next: InspectorTab) => {
    setTab(next);
    if (writeWide) setSideOpen(true);
  };
  const formRef = useRef<HTMLFormElement>(null);

  // A field focused in the form outlines its regions in the preview.
  useEffect(() => {
    const form = formRef.current;
    if (!form || !channel) return;
    const onFocusIn = (event: FocusEvent) => {
      const at = (event.target as Element | null)?.closest?.("[data-item-path], [data-path]");
      const path = at?.getAttribute("data-path") ?? at?.getAttribute("data-item-path");
      if (path) channel.highlight({ entry: target.entry, path });
    };
    form.addEventListener("focusin", onFocusIn);
    return () => form.removeEventListener("focusin", onFocusIn);
  }, [channel, target.entry, layout]);

  // Focus a field named in the address (a problem in another locale linked here, a region clicked in the preview), and
  // outline it in the preview itself: a form that just mounted can focus the field before the listener above is on it
  // (the channel sends the outline again once the overlay is listening).
  useEffect(() => {
    if (!focusField) return;
    channel?.highlight({ entry: target.entry, path: focusField });
    revealPath(focusField);
  }, [focusField, channel, target.entry]);

  // A region clicked in the preview: its field focused here (another locale's or another entry's form opened at it).
  const focusFromPreview = useLatest((focus: FocusRequest) => {
    const search = (locale: string | null) => ({ ...(locale ? { locale } : {}), ...(target.changeset ? { changeset: target.changeset } : {}), field: focus.path });
    if (focus.entry !== target.entry) {
      void navigate({ to: "/entries/$id", params: { id: focus.entry }, search: search(focus.locale) });
      return;
    }
    if (type.localized && target.locale !== null && focus.locale !== target.locale) {
      void navigate({ to: "/entries/$id", params: { id: target.entry }, search: search(focus.locale) });
      return;
    }
    showForm();
    // The sheet makes way for the field it points at (focus goes to the field, not back to Preview), once the page
    // behind it is no longer inert.
    if (sheetOpen) {
      closeSheet(false);
      requestAnimationFrame(() => revealPath(focus.path));
    } else revealPath(focus.path);
  });

  // A page the person navigated to in the preview: its entry (or this entry's other locale) opened, in this layer. The
  // router asks the open form first, as any navigation does; the frame stays on the page.
  const follow = useLatest((place: PreviewPlace) => {
    if (place.entry === target.entry && (!type.localized || place.locale === null || place.locale === target.locale)) return;
    void navigate({ to: "/entries/$id", params: { id: place.entry }, search: { ...(place.locale ? { locale: place.locale } : {}), ...(target.changeset ? { changeset: target.changeset } : {}) } });
  });

  // Status changes said aloud: a write that didn't arrive, a lease taken over.
  const lastState = useRef(session.state);
  useEffect(() => {
    if (session.state === "unsaved" && lastState.current !== "unsaved") announce(t("editor.save.unsavedAnnounce"));
    lastState.current = session.state;
  }, [session.state, announce, t]);

  const runCheck = async () => {
    setCheck({ state: "running" });
    showTab("problems");
    await session.flush();
    try {
      let errors: ProblemError[] = [];
      const notices: EntryProblem[] = [];
      let other: unknown = null;
      let elsewhere: { changeset: string; count: number } | null = null;
      if (target.changeset) {
        const result = await api.call("changesets.validate", { changeset: target.changeset });
        const all = result.problems ?? [];
        const items = all.length > 0 ? all : result.problem ? [{ entry: null, problem: result.problem }] : [];
        for (const item of items) {
          const listed = (item.problem.errors ?? []) as ProblemError[];
          if (item.entry === target.entry) {
            const pages = cyclePages(item.problem.reason, item.problem.extensions);
            const explained = explainProblem(item.problem.reason, item.problem.extensions, i18n);
            if (listed.length > 0 && pages.length === 0) {
              errors.push(...listed);
            } else {
              // A problem about the entry as a whole: keep the problem's own reason/code, never a made-up field error.
              const code = item.problem.reason ?? (typeof item.problem.code === "string" ? item.problem.code : "problem");
              notices.push({
                code,
                title: explained?.title ?? item.problem.title,
                message: explained?.message ?? item.problem.detail ?? item.problem.title,
                hint: explained?.hint ?? item.problem.hint ?? null,
                pages,
              });
            }
          } else if (item.entry === null) {
            errors.push(...listed.filter((e) => e.entry === target.entry));
          }
        }
        if (!result.valid && errors.length === 0 && notices.length === 0) {
          const count = result.problemCount ?? 0;
          elsewhere = { changeset: target.changeset, count: count > 0 ? count : items.length };
        }
      } else {
        try {
          await api.call("entries.publish", { entry: target.entry }, { dryRun: true });
        } catch (error) {
          if (isAroniaError(error) && error.fieldErrors.length > 0) errors = error.fieldErrors;
          else other = error;
        }
      }
      const mine = errors.filter((e) => e.entry === undefined || e.entry === target.entry);
      const problems: FoundProblem[] = [
        ...mine.map((error): FoundProblem => {
          const locale = error.locale ?? null;
          const here = locale === null || locale === target.locale;
          const path = here ? pointerToPath(model, type.fields, session.values, error.pointer) : null;
          const field = error.pointer.startsWith("/fields/") ? (error.pointer.split("/")[2] ?? null) : null;
          return { error, path, field, locale };
        }),
        ...notices.map((notice): FoundProblem => ({ notice, path: null, field: null, locale: null })),
      ];
      setCheck({ state: "done", problems, other, elsewhere });
      announce(problems.length === 0 && !other && !elsewhere ? t("problems.none") : problems.length === 0 && elsewhere ? t("problems.elsewhere") : t("problems.found", { count: problems.length }));
    } catch (error) {
      setCheck({ state: "done", problems: [], other: error });
    }
  };

  const goTo = (p: FoundProblem) => {
    if (p.locale !== null && p.locale !== target.locale) {
      void navigate({
        to: "/entries/$id",
        params: { id: target.entry },
        search: { locale: p.locale, ...(target.changeset ? { changeset: target.changeset } : {}), ...(p.field ? { field: p.field } : {}) },
      });
      return;
    }
    if (p.path) {
      // The Fields panel is shown before its field is focused (a hidden panel's inputs take no focus).
      showForm();
      revealPath(p.path);
    }
  };

  const otherLeases = othersLeases(sys.leases, target, me?.user.id ?? null, adminClient);
  const typeName = typeLabel(model, type.key);
  const leasedBy = session.warnings.filter((w) => w.code === "leasedBy");
  const canDiscard = mayRun(access.data, "drafts.discard") && !readOnly;
  const mayPublishHere = rights.variant.includes("content.publish");
  // Publish: the changeset's in a changeset; the shared draft's, or Request review where it needs approval.
  const needsApproval = target.changeset === null && !publishesDirectly(access.data, sys.site, type.key);
  const publishAction: "changeset" | "entry" | "request" | null =
    target.changeset !== null
      ? mayRun(access.data, "changesets.publish")
        ? "changeset"
        : null
      : needsApproval
        ? mayRun(access.data, "changesets.create") && mayRun(access.data, "changesets.addEntry") && canWrite
          ? "request"
          : null
        : mayRun(access.data, "entries.publish") && mayPublishHere
          ? "entry"
          : null;
  const compareOptions = existing.filter((l) => l !== target.locale).map((l) => ({ id: l, label: i18n.languageName(l) }));
  const title = liveTitle && liveTitle.length > 0 ? liveTitle : t("entry.untitled");
  const [entryAction, setEntryAction] = useState<EntryAction | null>(null);

  // The header's "…" menu: everything but History and the primary action.
  const menu: HeaderAction[] = [
    { id: "check", label: t("problems.check"), icon: "alert", disabled: check.state === "running" },
    ...(mayRun(access.data, "drafts.checkpoint") ? [{ id: "checkpoint", label: t("editor.saveVersion"), icon: "history" as const, disabled: readOnly }] : []),
    ...(mayRun(access.data, "entries.duplicate") ? [{ id: "duplicate", label: t("content.action.duplicate"), icon: "copy" as const }] : []),
    ...(mayRun(access.data, "entries.unpublish") && mayPublishHere && sys.publishedAt ? [{ id: "unpublish", label: t("content.action.unpublish"), icon: "close" as const, apart: true }] : []),
    ...(canDiscard ? [{ id: "discard", label: t("discard.open"), icon: "trash" as const, danger: true, apart: true }] : []),
    ...(mayRun(access.data, "entries.delete") && rights.invariant.includes("content.delete") ? [{ id: "delete", label: t("content.action.delete"), icon: "trash" as const, danger: true, apart: true }] : []),
  ];
  const onMenu = (id: string) => {
    if (id === "check") void runCheck();
    else if (id === "checkpoint") setCheckpointOpen(true);
    else if (id === "discard") setDiscardOpen(true);
    else if (id === "duplicate" || id === "unpublish" || id === "delete") {
      void session.flush();
      setEntryAction(id);
    }
  };
  const workingState = useWorkingState();

  // Fields the working changeset changes: the entry's draft there against what is published (entries.diff), marked
  // in the changeset colour. An entry never published has nothing to compare with: nothing is marked.
  const mayDiff = target.changeset !== null && mayRun(access.data, "entries.diff");
  const diff = useQuery({
    queryKey: ["editor-changed", target.entry, target.locale, target.changeset, sys.revision],
    enabled: mayDiff && sys.publishedAt !== null,
    retry: false,
    placeholderData: keepPreviousData,
    queryFn: () => api.call("entries.diff", { entry: target.entry, from: "published", to: "draft", ...(target.locale ? { locale: target.locale } : {}), ...(target.changeset ? { changeset: target.changeset } : {}) }),
  });
  const changed = useMemo((): ChangedFields | null => {
    if (!mayDiff || !diff.data) return null;
    const fields = new Set<string>();
    for (const part of diff.data.parts) if (part.locale === null || part.locale === target.locale) for (const change of part.changes) fields.add(topField(change.path));
    return { name: workingState.title, fields };
  }, [mayDiff, diff.data, target.locale, workingState.title]);
  const form = useMemo(() => ({ ...ctx, changed }), [ctx, changed]);

  // What the person points at in the pane for the assistant (M22-C) is labelled from the form when it is this entry, and
  // the form is saved before the turn, so the host reads what is typed.
  const pointValues = useCallback(
    (entry: string, locale: string | null): PointedSession | null =>
      entry === target.entry && (locale === null || target.locale === null || locale === target.locale)
        ? { type: type.key, values: session.values, title: titleOf(type, session.values) ?? sys.title ?? null, flush: () => session.saved() }
        : null,
    [session, target.entry, target.locale, type, sys.title],
  );
  // What the frame around the form shows: the arrangement, translation mode and the preview of this entry.
  const pane = useMemo(
    (): PaneSpec | null =>
      previewable && previewSite !== null && template !== null
        ? {
            site: previewSite,
            template,
            target: { entry: target.entry, locale: target.locale, changeset: target.changeset },
            usesLocale,
            model,
            routed: type.hasRoute,
            url: sys.url,
            title,
            onFocus: focusFromPreview,
            onFollow: follow,
            fields: pageFields,
            onEdit: editFromPage,
            onPageLoad: endPageEdit,
            pointValues,
          }
        : null,
    [previewable, previewSite, template, target.entry, target.locale, target.changeset, usesLocale, model, type.hasRoute, sys.url, title, focusFromPreview, follow, pageFields, editFromPage, endPageEdit, pointValues],
  );
  useLayoutEffect(() => setChrome({ layout: ownLayout, translating, pane, side }), [setChrome, ownLayout, translating, pane, side]);

  const problemsPanel = <ProblemsPanel check={check} model={model} type={type} onGo={goTo} changeset={target.changeset} onCheck={() => void runCheck()} />;
  const problemCount = check.state === "done" && check.problems.length > 0 ? i18n.number(check.problems.length) : null;
  const tabs: readonly TabItem<InspectorTab>[] = [
    writing ? { id: "fields", label: t("write.tab"), icon: "pencil" } : { id: "fields", label: t("editor.tab.fields"), icon: "pencil" },
    { id: "problems", label: t("problems.title"), icon: "alert", count: problemCount },
    { id: "details", label: t("editor.details"), icon: "info" },
  ];
  const sideTabs: readonly TabItem<InspectorTab>[] = [
    { id: "preview", label: t("preview.title"), icon: "preview" },
    { id: "problems", label: t("problems.title"), icon: "alert", count: problemCount },
    { id: "details", label: t("editor.details"), icon: "info" },
  ];
  const sheet = layout === "narrow";
  const tabsOf = writeWide ? "editor-side" : "editor-inspector";
  const panel = (id: InspectorTab) => ({ role: "tabpanel", id: tabIds(tabsOf, id).panel, "aria-labelledby": tabIds(tabsOf, id).tab, hidden: frame.pending || shownTab !== id });
  const holders = otherLeases.map((l, i) => ({ key: `${l.actor.id}|${l.actor.client ?? ""}|${i}`, name: holderName(l, t, adminClient), agent: throughAgent(l.actor, adminClient) }));
  const leaseHolderAgent = lease.holder ? throughAgent(lease.holder.actor, adminClient) : false;

  return (
    <FormContext.Provider value={form}>
      {createPortal(
        <EditorHeader
          title={title}
          typeName={typeName}
          layer={{ changeset: target.changeset, name: target.changeset ? workingState.title : t("working.shared"), agent: target.changeset ? workingState.agent : false }}
          save={<SaveIndicator state={session.state} savedAt={session.savedAt} onRetry={() => void session.retry()} />}
          locales={target.locale && type.localized ? <LocaleSwitcher target={target} statuses={statuses} canAdd={mayRun(access.data, "entries.addLocale") && !readOnly} onAdd={setAdding} /> : null}
          translate={type.localized && target.locale ? { on: translating, onChange: setTranslating } : null}
          others={holders}
          problems={check.state === "done" ? check.problems.length : null}
          onProblems={() => {
            showTab("problems");
            requestAnimationFrame(() => document.getElementById(tabIds(tabsOf, "problems").tab)?.focus());
          }}
          onHistory={mayRun(access.data, "entries.versions") ? () => setHistoryOpen(true) : null}
          primary={
            publishAction
              ? {
                  label: publishAction === "changeset" ? t("publish.changeset.open") : publishAction === "request" ? t("publish.request.open") : t("publish.entry.open"),
                  icon: publishAction === "request" ? "review" : "check",
                  disabled: session.state === "unsaved",
                  onPress: () => {
                    void session.flush();
                    setPublishing(true);
                  },
                }
              : null
          }
          menu={menu}
          onMenu={onMenu}
          preview={
            sheet
              ? { open: sheetOpen, onOpen: frame.openSheet, ref: frame.previewButton }
              : writeWide
                ? {
                    open: side === "preview",
                    toggle: true,
                    ref: frame.previewButton,
                    onOpen: () => {
                      if (side === "preview") setSideOpen(false);
                      else {
                        setTab("preview");
                        setSideOpen(true);
                      }
                    },
                  }
                : null
          }
          arrangement={opensInWriteMode(type) && !translating ? { value: choice, onChange: choose } : null}
        />,
        frame.header,
      )}
      {createPortal(
        writeWide ? (
          // The write arrangement: the document is the main area, with nothing to switch to (its side column has the rest).
          frame.pending ? (
            <Loading label={t("common.loading")} />
          ) : (
            <div className="inspector-panel write-panel" data-testid="write-panel">
            {translating ? (
              <div className="translation-bar" data-testid="translation-bar">
                {compare === null ? (
                  <p className="muted">{t("translation.none")}</p>
                ) : (
                  <SelectField label={t("translation.compareWith")} value={compare} onChange={setCompareWith} options={compareOptions} />
                )}
              </div>
            ) : null}

            {lease.status === "other" && lease.holder ? (
              <EditorNote
                agent={leaseHolderAgent}
                testId="lease-other"
                title={t("lease.other.title", { name: holderName(lease.holder, t, adminClient) })}
                text={t("lease.other.text")}
                action={
                  <Button variant="primary" size="sm" onPress={() => void takeOver()}>
                    {t("lease.takeOver")}
                  </Button>
                }
              />
            ) : null}
            {lease.status === "takenOver" ? (
              <EditorNote
                agent={leaseHolderAgent}
                testId="lease-taken"
                title={t("lease.taken.title", { name: lease.holder ? holderName(lease.holder, t, adminClient) : t("lease.someone") })}
                text={t("lease.taken.text")}
                action={
                  <Button variant="primary" size="sm" onPress={() => void takeOver()}>
                    {t("lease.takeBack")}
                  </Button>
                }
              />
            ) : null}
            {movedTo ? (
              <Notice tone="info" role="status" testId="editor-moved" title={t("editor.moved.title")}>
                <p>
                  {i18n.rich("editor.moved.text", {
                    changeset: (
                      <Link to="/changesets/$id" params={{ id: movedTo.id }} search={{}}>
                        {movedTo.title}
                      </Link>
                    ),
                  })}
                </p>
                <div className="buttons">
                  <Button onPress={() => setMovedTo(null)} data-testid="editor-moved-dismiss">
                    {t("editor.moved.dismiss")}
                  </Button>
                </div>
              </Notice>
            ) : null}
            {outsideLimits && sys.site === null ? (
              // A shared entry the person's grants don't cover (a grant limited to a site never does): sys.rights says so.
              <Notice tone="info" title={t("editor.sharedReadOnly")} testId="editor-shared-read-only">
                <p>{t("editor.sharedReadOnlyText")}</p>
              </Notice>
            ) : outsideLimits ? (
              <Notice tone="info" title={t("editor.outsideLimits")} testId="editor-outside-limits">
                <p>{t("editor.outsideLimitsText")}</p>
              </Notice>
            ) : !canWrite ? (
              <Notice tone="info" title={t("editor.noWrite")} />
            ) : null}
            {leasedBy.length > 0 && lease.status === "mine" ? (
              <Notice tone="warning" testId="leased-by">
                {leasedBy.map((w, i) => (
                  <p key={i}>{w.message}</p>
                ))}
              </Notice>
            ) : null}
            {noPreviewOn !== null ? (
              <Notice tone="info" title={t("editor.noPreview", { site: siteLabelOf(sites, noPreviewOn, i18n.lang) })} testId="editor-no-preview">
                <p>{t("editor.noPreviewText", { site: siteLabelOf(sites, noPreviewOn, i18n.lang), key: `Aronia:Sites:${noPreviewOn}:PreviewUrl` })}</p>
              </Notice>
            ) : null}
            <MarkersNotice count={session.markers.length} />
            <UnsavedNotice session={session} model={model} type={type} />
            <form
              ref={formRef}
              className="editor-form"
              aria-label={t("editor.formLabel", { type: typeName })}
              onSubmit={(e) => {
                e.preventDefault();
                void session.flush();
              }}
            >
              {writing ? <WriteDocument type={type} /> : <FormSections fields={type.fields} owner={{ type: type.key }} />}
            </form>
            </div>
          )
        ) : (
          <>
            {frame.pending ? <Loading label={t("common.loading")} /> : <TabBar label={t("editor.inspector")} prefix="editor-inspector" tabs={tabs} selected={shownTab} onSelect={setTab} className="inspector-tabs" />}
            <div className={`inspector-panel inspector-fields${writing ? " write-panel" : ""}`} {...panel("fields")}>
            {translating ? (
              <div className="translation-bar" data-testid="translation-bar">
                {compare === null ? (
                  <p className="muted">{t("translation.none")}</p>
                ) : (
                  <SelectField label={t("translation.compareWith")} value={compare} onChange={setCompareWith} options={compareOptions} />
                )}
              </div>
            ) : null}

            {lease.status === "other" && lease.holder ? (
              <EditorNote
                agent={leaseHolderAgent}
                testId="lease-other"
                title={t("lease.other.title", { name: holderName(lease.holder, t, adminClient) })}
                text={t("lease.other.text")}
                action={
                  <Button variant="primary" size="sm" onPress={() => void takeOver()}>
                    {t("lease.takeOver")}
                  </Button>
                }
              />
            ) : null}
            {lease.status === "takenOver" ? (
              <EditorNote
                agent={leaseHolderAgent}
                testId="lease-taken"
                title={t("lease.taken.title", { name: lease.holder ? holderName(lease.holder, t, adminClient) : t("lease.someone") })}
                text={t("lease.taken.text")}
                action={
                  <Button variant="primary" size="sm" onPress={() => void takeOver()}>
                    {t("lease.takeBack")}
                  </Button>
                }
              />
            ) : null}
            {movedTo ? (
              <Notice tone="info" role="status" testId="editor-moved" title={t("editor.moved.title")}>
                <p>
                  {i18n.rich("editor.moved.text", {
                    changeset: (
                      <Link to="/changesets/$id" params={{ id: movedTo.id }} search={{}}>
                        {movedTo.title}
                      </Link>
                    ),
                  })}
                </p>
                <div className="buttons">
                  <Button onPress={() => setMovedTo(null)} data-testid="editor-moved-dismiss">
                    {t("editor.moved.dismiss")}
                  </Button>
                </div>
              </Notice>
            ) : null}
            {outsideLimits && sys.site === null ? (
              // A shared entry the person's grants don't cover (a grant limited to a site never does): sys.rights says so.
              <Notice tone="info" title={t("editor.sharedReadOnly")} testId="editor-shared-read-only">
                <p>{t("editor.sharedReadOnlyText")}</p>
              </Notice>
            ) : outsideLimits ? (
              <Notice tone="info" title={t("editor.outsideLimits")} testId="editor-outside-limits">
                <p>{t("editor.outsideLimitsText")}</p>
              </Notice>
            ) : !canWrite ? (
              <Notice tone="info" title={t("editor.noWrite")} />
            ) : null}
            {leasedBy.length > 0 && lease.status === "mine" ? (
              <Notice tone="warning" testId="leased-by">
                {leasedBy.map((w, i) => (
                  <p key={i}>{w.message}</p>
                ))}
              </Notice>
            ) : null}
            {noPreviewOn !== null ? (
              <Notice tone="info" title={t("editor.noPreview", { site: siteLabelOf(sites, noPreviewOn, i18n.lang) })} testId="editor-no-preview">
                <p>{t("editor.noPreviewText", { site: siteLabelOf(sites, noPreviewOn, i18n.lang), key: `Aronia:Sites:${noPreviewOn}:PreviewUrl` })}</p>
              </Notice>
            ) : null}
            <MarkersNotice count={session.markers.length} />
            <UnsavedNotice session={session} model={model} type={type} />
            <form
              ref={formRef}
              className="editor-form"
              aria-label={t("editor.formLabel", { type: typeName })}
              onSubmit={(e) => {
                e.preventDefault();
                void session.flush();
              }}
            >
              {writing ? <WriteDocument type={type} /> : <FormSections fields={type.fields} owner={{ type: type.key }} />}
            </form>
            </div>
          <div className="inspector-panel" {...panel("problems")}>
            {problemsPanel}
          </div>
          <div className="inspector-panel" {...panel("details")}>
            <EntryPanel entry={sys} target={target} statuses={statuses} others={otherLeases} />
            <VisibilityPanel
              sys={sys}
              target={target}
              model={model}
              type={type}
              onChanged={(message) => {
                announce(message);
                // The entry's sys read again (its own visibility, and whether the changeset changes it), in the form
                // as it is: nothing in the draft changed, so the form and its tab stay.
                void api
                  .call("entries.get", { entry: target.entry, locale: target.locale, changeset: target.changeset })
                  .then((now) => session.refreshed(now))
                  .catch(() => undefined);
              }}
            />
            {type.assetKind !== null ? <WhereUsedPanel target={target} usesLocale={usesLocale} model={model} /> : null}
          </div>
          </>
        ),
        frame.inspector,
      )}
      {writeWide
        ? createPortal(
            <>
              {frame.pending ? null : <TabBar label={t("write.side")} prefix="editor-side" tabs={sideTabs} selected={shownTab} onSelect={showTab} className="inspector-tabs" />}
          <div className="inspector-panel" {...panel("problems")}>
            {problemsPanel}
          </div>
          <div className="inspector-panel" {...panel("details")}>
            <EntryPanel entry={sys} target={target} statuses={statuses} others={otherLeases} />
            <VisibilityPanel
              sys={sys}
              target={target}
              model={model}
              type={type}
              onChanged={(message) => {
                announce(message);
                // The entry's sys read again (its own visibility, and whether the changeset changes it), in the form
                // as it is: nothing in the draft changed, so the form and its tab stay.
                void api
                  .call("entries.get", { entry: target.entry, locale: target.locale, changeset: target.changeset })
                  .then((now) => session.refreshed(now))
                  .catch(() => undefined);
              }}
            />
            {type.assetKind !== null ? <WhereUsedPanel target={target} usesLocale={usesLocale} model={model} /> : null}
          </div>
            </>,
            frame.side,
          )
        : null}
      <CheckpointDialog isOpen={checkpointOpen} onOpenChange={setCheckpointOpen} session={session} onDone={() => announce(t("editor.versionSaved"))} />
      <HistoryDrawer
        isOpen={historyOpen}
        onOpenChange={setHistoryOpen}
        target={target}
        entryType={type.key}
        session={session}
        readOnly={readOnly}
        onRestored={(v) => announce(t("history.restored", { number: v.number }))}
        onReread={() => void reread()}
      />
      {canDiscard ? (
        <DiscardDialog
          isOpen={discardOpen}
          onOpenChange={setDiscardOpen}
          target={target}
          session={session}
          model={model}
          type={type}
          onDiscarded={() => {
            announce(t("discard.done"));
            void onReload();
          }}
        />
      ) : null}
      <EntryActionDialog
        action={entryAction}
        entry={target.entry}
        title={title}
        changeset={target.changeset}
        page={type.hasRoute}
        onClose={() => setEntryAction(null)}
        onDone={(action, result) => {
          announce(t("content.action.done", { title }));
          if (action === "duplicate") void navigate({ to: "/entries/$id", params: { id: result.entry.id }, search: { ...(target.locale ? { locale: target.locale } : {}), ...(target.changeset ? { changeset: target.changeset } : {}) } });
          else if (action === "delete") void navigate({ to: "/content" });
          else void onReload();
        }}
      />
      <AddLocaleDialog locale={adding} onClose={() => setAdding(null)} target={target} session={session} existing={existing} />
      {publishAction === "changeset" && target.changeset ? (
        <PublishChangesetDialog changeset={target.changeset} isOpen={publishing} onOpenChange={setPublishing} onPublished={() => announce(t("publish.changeset.done"))} />
      ) : publishAction === "entry" || publishAction === "request" ? (
        <PublishEntryDialog
          isOpen={publishing}
          onOpenChange={setPublishing}
          session={session}
          target={target}
          model={model}
          type={type}
          title={title}
          onPublished={() => {
            announce(t("publish.entry.done"));
            void onReload();
          }}
          onMoved={(changeset) => {
            setMovedTo(changeset);
            void onReload();
          }}
        />
      ) : null}
      {leaving}
    </FormContext.Provider>
  );
}

/** A stable callback that always runs the latest `fn` (what the frame holds keeps working as the form re-renders). */
function useLatest<A extends unknown[]>(fn: (...args: A) => void): (...args: A) => void {
  const ref = useRef(fn);
  useLayoutEffect(() => {
    ref.current = fn;
  });
  return useCallback((...args: A) => ref.current(...args), []);
}

/**
 * The narrow arrangement's preview sheet is a modal dialog while it is open: focus moves into it (its close button),
 * everything outside it is inert (so Tab, a screen reader's browse mode and a click stay in it), and Escape closes it;
 * the editor puts focus back on Preview.
 */
function useSheet(open: boolean, ref: { current: HTMLElement | null }, onClose: () => void) {
  const close = useRef(onClose);
  close.current = onClose;
  useEffect(() => {
    const sheet = ref.current;
    if (!open || !sheet) return;
    const made: Element[] = [];
    for (let node: Element = sheet; node.parentElement && node !== document.body; node = node.parentElement) {
      for (const sibling of node.parentElement.children) {
        // The editor's announcer stays live: what it says while the sheet is open (a save that didn't arrive) is heard.
        if (sibling === node || sibling.hasAttribute("inert") || sibling.classList.contains("editor-scrim") || sibling.hasAttribute("aria-live")) continue;
        sibling.setAttribute("inert", "");
        made.push(sibling);
      }
    }
    // Focus to Close once it is drawn (the pane is made on the first opening, its toolbar a moment later).
    let frame = 0;
    const focusClose = (tries: number) => {
      const button = sheet.querySelector<HTMLElement>("[data-testid='preview-close']");
      if (button) button.focus();
      else if (tries > 0) frame = requestAnimationFrame(() => focusClose(tries - 1));
    };
    frame = requestAnimationFrame(() => focusClose(60));
    const onKey = (event: KeyboardEvent) => {
      if (event.key !== "Escape") return;
      event.preventDefault();
      close.current();
    };
    document.addEventListener("keydown", onKey);
    return () => {
      cancelAnimationFrame(frame);
      document.removeEventListener("keydown", onKey);
      for (const element of made) element.removeAttribute("inert");
    };
  }, [open, ref]);
}

/**
 * A note above the form about someone else's work here (their lease, taken over): a person's as an attention notice;
 * an agent's neutral, its spark and name carrying it (13, Look and layout).
 */
function EditorNote({ agent, title, text, action, testId }: { agent: boolean; title: string; text: string; action: ReactNode; testId: string }) {
  if (!agent) {
    return (
      <Notice tone="warning" role="alert" testId={testId} title={title}>
        <p>{text}</p>
        <div className="buttons">{action}</div>
      </Notice>
    );
  }
  return (
    <div className="editor-note" role="alert" data-testid={testId}>
      <Icon name="spark" className="agent-spark" />
      <div className="editor-note-text">
        <p className="editor-note-title">{title}</p>
        <p>{text}</p>
      </div>
      {action}
    </div>
  );
}

/** A field's row in the form, if it is there. */
function rowOf(path: string): HTMLElement | null {
  return document.querySelector<HTMLElement>(`.editor-form [data-path="${CSS.escape(path)}"]`) ?? document.getElementById(idFor(path));
}

/**
 * Marks the field reached from the preview or the Problems tab (the violet edge, `.form-field[data-target]`) until focus
 * or a click goes somewhere outside it.
 */
export function markTarget(row: HTMLElement) {
  for (const other of document.querySelectorAll(".form-field[data-target]")) other.removeAttribute("data-target");
  row.setAttribute("data-target", "");
  const clear = (event: Event) => {
    if (event.target instanceof Node && row.contains(event.target)) return;
    row.removeAttribute("data-target");
    document.removeEventListener("focusin", clear, true);
    document.removeEventListener("pointerdown", clear, true);
  };
  // After this turn: the focus this reveal moves isn't a move away.
  setTimeout(() => {
    document.addEventListener("focusin", clear, true);
    document.addEventListener("pointerdown", clear, true);
  });
}

/** Moves focus to a field (and scrolls it into view), and marks it. */
function focusRow(row: HTMLElement) {
  const focus = () => {
    row.scrollIntoView({ block: "center" });
    markTarget(row);
    focusTarget(row).focus();
  };
  // Shown already: focused at once. Otherwise (collapsed list items around it, which open first, or the form's tab
  // being switched to) once the change is drawn.
  if (row.closest("[hidden]") === null) {
    focus();
    return;
  }
  for (let body = row.closest<HTMLElement>(".item-body[hidden]"); body; body = body.parentElement?.closest<HTMLElement>(".item-body[hidden]") ?? null) {
    body.closest(".item-card")?.querySelector<HTMLButtonElement>(":scope > .item-head .item-toggle")?.click();
  }
  requestAnimationFrame(focus);
}

/**
 * Focuses the field at a path: the field itself once it is drawn (a rich-text component's fields come with its editor's
 * chunk, so a missing row is looked for again for a moment), else the closest field it sits in.
 */
function revealPath(path: string, attempt = 0) {
  // Open the collapsed items it is in; their bodies are hidden until they render open.
  document.dispatchEvent(new CustomEvent(REVEAL_EVENT, { detail: path }));
  const found = rowOf(path);
  const row = found && !found.closest("[hidden]") ? found : null;
  if (row) {
    focusRow(row);
    return;
  }
  if (attempt < 15) {
    setTimeout(() => revealPath(path, attempt + 1), 100);
    return;
  }
  for (let up = parentPath(path); up !== null; up = parentPath(up)) {
    const found = rowOf(up);
    if (found) {
      focusRow(found);
      return;
    }
  }
}

export function ProblemsPanel({ check, model, type, changeset = null, onGo, onCheck }: { check: Check; model: FormModel; type: TypeDef; changeset?: string | null; onGo: (p: FoundProblem) => void; onCheck?: () => void }) {
  const i18n = useI18n();
  const { t } = i18n;
  const label = (p: FoundProblem): string | null => {
    const key = p.path ? topOf(p.path) : p.field;
    const def = key ? type.fields.find((f) => f.key === key) : undefined;
    return def ? fieldLabel(model, { type: type.key }, def, builtInLabel(t)) : null;
  };
  return (
    <section className="panel editor-problems" aria-labelledby="editor-problems-title" data-testid="problems-panel">
      <header className="panel-header">
        <h2 id="editor-problems-title" className="panel-title">
          {t("problems.title")}
        </h2>
        {check.state === "done" && check.problems.length > 0 ? <span className="panel-count">{i18n.number(check.problems.length)}</span> : null}
        {onCheck ? (
          <Button size="sm" className="problems-check" onPress={onCheck} isDisabled={check.state === "running"} data-testid="problems-check">
            {check.state === "done" ? t("problems.checkAgain") : t("problems.check")}
          </Button>
        ) : null}
      </header>
      <div className="panel-body">
        {check.state === "idle" ? <p className="muted">{t("problems.idle")}</p> : null}
        {check.state === "running" ? <Loading label={t("problems.running")} /> : null}
        {check.state === "done" && check.other ? <ProblemNotice error={check.other} /> : null}
        {check.state === "done" && check.elsewhere ? (
          <Notice tone="warning" role="alert" testId="problems-elsewhere">
            <p>{t("problems.elsewhere")}</p>
            <Link to="/changesets/$id" params={{ id: check.elsewhere.changeset }} className="text-link" data-testid="problems-elsewhere-link">
              {t("problems.openChangeset")}
            </Link>
          </Notice>
        ) : null}
        {check.state === "done" && check.problems.length === 0 && !check.other && !check.elsewhere ? (
          <p className="problems-none">
            <Icon name="check" /> {t("problems.none")}
          </p>
        ) : null}
        {check.state === "done" && check.problems.length > 0 ? (
          <ul className="problems-list">
            {check.problems.map((p, i) => {
              const field = label(p);
              return (
                <li key={i} className="problem-item" data-code={p.error ? p.error.code : p.notice.code}>
                  {p.error ? (
                    <p className="problem-message">{errorText(p.error, i18n)}</p>
                  ) : (
                    <>
                      {p.notice.title !== p.notice.message ? <p className="problem-message">{p.notice.title}</p> : null}
                      <p className="problem-message">{p.notice.message}</p>
                      <CyclePages pages={p.notice.pages ?? []} changeset={changeset} />
                      {p.notice.hint ? <p className="notice-hint">{p.notice.hint}</p> : null}
                    </>
                  )}
                  <p className="problem-where">
                    {field ? <span>{field}</span> : null}
                    {p.locale ? <span className="chip">{i18n.languageName(p.locale)}</span> : null}
                    {p.path || p.field ? (
                      <Button size="sm" variant="quiet" onPress={() => onGo(p)}>
                        {t("problems.goTo")}
                      </Button>
                    ) : null}
                  </p>
                </li>
              );
            })}
          </ul>
        ) : null}
      </div>
    </section>
  );
}

export function EntryPanel({ entry, target, statuses, others }: { entry: Entry["sys"]; target: EditorTarget; statuses: readonly LocaleStatus[]; others: readonly Lease[] }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const adminClient = useAdminClient();
  const present = statuses.filter((s) => s.status !== null);
  const events = useQuery({
    queryKey: ["editor-last-edit", target.entry, entry.revision],
    queryFn: () => api.call("entries.events", { entry: target.entry, limit: 10 }),
  });
  const lastEdit = events.data?.items.find((e) => e.type === "entry.draftSaved" || e.type === "entry.published" || e.type === "entry.created");
  return (
    <section className="panel editor-entry" aria-labelledby="editor-entry-title">
      <header className="panel-header">
        <h2 id="editor-entry-title" className="panel-title">
          {t("editor.entry")}
        </h2>
      </header>
      <div className="panel-body">
        <dl className="facts">
          {present.length > 0 ? (
            <div>
              <dt>{t("editor.locales")}</dt>
              <dd>
                <ul className="locale-list">
                  {present.map(({ locale, status }) => {
                    const current = locale === target.locale;
                    return (
                      <li key={locale}>
                        <Link
                          to="/entries/$id"
                          params={{ id: target.entry }}
                          search={{ locale, ...(target.changeset ? { changeset: target.changeset } : {}) }}
                          aria-current={current ? "page" : undefined}
                          className={`locale-link${current ? " locale-link-current" : ""}`}
                        >
                          {i18n.languageName(locale)}
                        </Link>
                        {status && status !== "unknown" ? <EntryStatusBadge status={status} /> : null}
                      </li>
                    );
                  })}
                </ul>
              </dd>
            </div>
          ) : (
            <div>
              <dt>{t("editor.status")}</dt>
              <dd>
                <EntryStatusBadge status={entry.status} />
              </dd>
            </div>
          )}
          <div>
            <dt>{t("editor.openNow")}</dt>
            <dd data-testid="open-now">{others.length > 0 ? i18n.list(others.map((l) => holderName(l, t, adminClient))) : t("editor.onlyYou")}</dd>
          </div>
          <div>
            <dt>{t("editor.lastEdit")}</dt>
            <dd>
              {lastEdit ? (
                <>
                  {actorName(lastEdit.actor, i18n)}, <RelativeTime value={lastEdit.at} />
                </>
              ) : (
                <RelativeTime value={entry.updatedAt} />
              )}
            </dd>
          </div>
          {entry.publishedAt ? (
            <div>
              <dt>{t("editor.published")}</dt>
              <dd>
                <RelativeTime value={entry.publishedAt} />
              </dd>
            </div>
          ) : null}
          {entry.url ? (
            <div>
              <dt>{t("editor.url")}</dt>
              <dd className="mono">{entry.url}</dd>
            </div>
          ) : null}
        </dl>
      </div>
    </section>
  );
}

export function CheckpointDialog({ isOpen, onOpenChange, session, onDone }: { isOpen: boolean; onOpenChange: (open: boolean) => void; session: EditorSession; onDone: () => void }) {
  const { t } = useI18n();
  const { api } = useApp();
  const [note, setNote] = useState("");
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  return (
    <ModalOverlay className="modal-overlay" isOpen={isOpen} onOpenChange={onOpenChange} isDismissable>
      <Modal className="modal">
        <Dialog className="dialog">
          {({ close }) => (
            <form
              onSubmit={(e) => {
                e.preventDefault();
                setBusy(true);
                setError(null);
                void session
                  .flush()
                  .then(() =>
                    api.call("drafts.checkpoint", {
                      entry: session.target.entry,
                      locale: session.target.locale,
                      ...(session.target.changeset ? { changeset: session.target.changeset } : { target: "shared" }),
                      ...(note.trim() ? { note: note.trim() } : {}),
                    }),
                  )
                  .then(() => {
                    setNote("");
                    close();
                    onDone();
                  })
                  .catch((err: unknown) => setError(err))
                  .finally(() => setBusy(false));
              }}
            >
              <Heading slot="title" className="dialog-title">
                {t("editor.saveVersion")}
              </Heading>
              <div className="dialog-body">
                <p>{t("editor.checkpoint.text")}</p>
                <div className="field">
                  <label className="field-label" htmlFor="checkpoint-note">
                    {t("editor.checkpoint.note")}
                  </label>
                  <input id="checkpoint-note" className="input" value={note} maxLength={500} onChange={(e) => setNote(e.target.value)} />
                </div>
                {error ? <ProblemNotice error={error} /> : null}
              </div>
              <div className="dialog-actions">
                <Button onPress={close}>{t("common.cancel")}</Button>
                <Button variant="primary" type="submit" isDisabled={busy}>
                  {t("editor.saveVersion")}
                </Button>
              </div>
            </form>
          )}
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}
