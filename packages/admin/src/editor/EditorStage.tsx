// The entry on the stage (docs/spec/13-admin.md#layout): the frame around the open form, which outlives it. The page, the
// document (write mode) or the form has the stage, from the window's top to the bar; the drawer stands on its right; and a
// strip over the bar has what the person must know now. It draws the page's modes in the bar. Not keyed by the entry, so
// going to another entry, or changing the mode, the drawer, the tab, the width or the language, keeps the page's frame
// where it is (a moved or remounted iframe loads its page again). The form is one element too: it goes between the stage
// and the drawer with its focus and its caret, and is never drawn twice.
import { createContext, useCallback, useContext, useEffect, useLayoutEffect, useMemo, useRef, useState, type ReactNode, type RefObject } from "react";
import { BarSlot, useCompactBar } from "../components/frame.js";
import { PageComments } from "../comments/PageComments.js";
import { Loading } from "../components/Problem.js";
import { useI18n } from "../i18n/i18n.js";
import type { PreviewPlace } from "../api.js";
import type { PointedSession } from "../assistant/pointing.js";
import type { DrawerTab } from "../model/drawer.js";
import type { FormModel } from "../model/form.js";
import { ModeControl, ModeToggle } from "./EditorBar.js";
import { DRAWER_TABS, useDrawer, type DrawerState } from "./EditorDrawer.js";
import { PreviewChannel, type EditOffer, type FocusRequest, type PageEdit, type PageFields, type RegionUpdate } from "./preview/link.js";
import { tabIds } from "./preview/layout.js";
import { PreviewPane, type Away } from "./preview/PreviewPane.js";
import { TextToolsSlot } from "./richtext/toolsSlot.js";
import type { ViewMenuProps } from "./preview/ViewMenu.js";
import type { EditorMode } from "./search.js";
import type { EditorTarget } from "./session.js";
import { TextToolsStrip, useLineInView } from "./TextToolsStrip.js";

/** What has the stage: the page, an asset's file, the write document, or the form as a plain document. */
export type StageView = "page" | "file" | "document" | "form";

/** What the form tells the frame around it. */
export interface EditorChrome {
  /** Null while it can't tell yet (the pages that use an entry without a page of its own are being read): kept. */
  stage: StageView | null;
  mode: EditorMode;
  /** The modes the person has here; with one there is nothing to choose. */
  modes: readonly EditorMode[];
  pane: PaneSpec | null;
  /** The person can write rich text here: its tools have their strip over the bar. */
  tools: boolean;
  /** Something typed isn't saved or waits for the person: the bar, which says it, stays in sight. */
  trouble: boolean;
  /** An earlier version has the stage, over what is there. */
  covered: boolean;
}

/** The page's part that is the form's: what it previews, and what a region clicked or a page followed does. */
export interface PaneSpec {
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
  onFollow: (place: PreviewPlace, back: () => void) => void;
  /** The form's fields the page may edit in place (M17-C), and what an edit from the page does. */
  fields: PageFields | null;
  onEdit: (edit: PageEdit, active: boolean) => void;
  /** The pane's page loaded again, or its frame went away: an edit open on the page ends there. */
  onPageLoad: () => void;
  /** Where the region of the field open over the page is, or how the person left it on the page. */
  onRegion: (region: RegionUpdate) => void;
  /** Text double-clicked while browsing, or null when what was offered for it goes. */
  onOffer: (offer: EditOffer | null) => void;
  /** The page showed, again after each load; `walked`: another one, which the person went to. */
  onShown: (walked: boolean) => void;
  /** The form's values, for what the person points at for the assistant when it is this entry (M22-C). */
  pointValues: (entry: string, locale: string | null) => PointedSession | null;
  /** The names of the fields the page still needs for an address, where the editor draws them, and whether they can only be read. */
  needs: readonly string[];
  onNeeds: (place: HTMLElement | null) => void;
  needsRead: boolean;
  /** A write in another tab or preview changed this language: the frame loads again. */
  reloadKey?: number;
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
    a.onRegion === b.onRegion &&
    a.onOffer === b.onOffer &&
    a.onShown === b.onShown &&
    a.pointValues === b.pointValues &&
    a.needs === b.needs &&
    a.onNeeds === b.onNeeds &&
    a.needsRead === b.needsRead &&
    a.reloadKey === b.reloadKey
  );
}

/** The elements the form draws into, each the frame's own. */
interface Places {
  /** The page's heading, first on the stage. */
  heading: HTMLElement;
  /** The form: on the stage, or in the drawer's Fields. */
  form: HTMLElement;
  drawerHead: HTMLElement;
  drawerPanels: HTMLElement;
  /** What the person must know now, over the bar. */
  strip: HTMLElement;
  /** An asset's file, large, while it has the stage: its field draws it there (`FileStageContext`). */
  file: HTMLElement;
  /** A tip about the bar, right on it: under the text's tools, so it touches the button it is about. */
  tip: HTMLElement;
  /** What an earlier version draws into while it has the stage (`EditorChrome.covered`). */
  cover: HTMLElement;
}

/** The frame around the form, which outlives it: its places, the page's channel, the drawer and the announcer. */
export interface EditorFrame extends Places {
  channel: PreviewChannel;
  /** What has the stage now. */
  stage: StageView | null;
  /** The entry's page is in a frame of its own already, shown or not. */
  paned: boolean;
  /** The next entry is being read: the form shows that instead of its fields. */
  pending: boolean;
  /** The person went to a page that is no entry's: nothing is offered for the entry before it, whose form is kept. */
  away: Away | null;
  drawer: DrawerState;
  /** The tab the drawer shows: Fields only where the form isn't on the stage. */
  tab: DrawerTab;
  /** Opens the drawer at a tab, with the focus on the tab. */
  openTab: (tab: DrawerTab) => void;
  /** The bar's button for the drawer: opens or closes it, as the person's choice. */
  toggleDrawer: () => void;
  closeDrawer: () => void;
  drawerButton: RefObject<HTMLButtonElement | null>;
  /** The person's choice of mode, for a bar without room for the modes. */
  onMode: (mode: EditorMode) => void;
  /** How the page is shown, for a bar without a button for it: null while no page has the stage. */
  view: RefObject<ViewMenuProps | null>;
  /** The bar's place for the language, after the modes. */
  localeSlot: HTMLElement | null;
  /** A region pressed on the page whose field another entry's form (or language's) opens over it. */
  arriving: RefObject<FocusRequest | null>;
  announce: (message: string) => void;
  setChrome: (chrome: EditorChrome) => void;
}

const EditorFrameContext = createContext<EditorFrame | null>(null);

export function useEditorFrame(): EditorFrame {
  const frame = useContext(EditorFrameContext);
  if (frame === null) throw new Error("The editor needs its EditorLayout.");
  return frame;
}

export function EditorLayout({ pending, editorKey, onMode, children }: { pending: boolean; editorKey: string; onMode: (mode: EditorMode) => void; children: ReactNode }) {
  const { t } = useI18n();
  const [chrome, setChromeState] = useState<EditorChrome>({ stage: null, mode: "browse", modes: [], pane: null, covered: false, tools: false, trouble: false });
  // One channel for the frame's life, whatever site it shows: the pane gives it each frame's origin (its site's preview
  // address), so an entry of another site, or another locale's host, keeps the frame's state (pointing, the fields).
  const channel = useMemo(() => new PreviewChannel(), []);
  const setChrome = useCallback((next: EditorChrome) => {
    setChromeState((before) => {
      const stage = next.stage ?? before.stage;
      const modes = next.modes.join() === before.modes.join() ? before.modes : next.modes;
      if (stage === before.stage && next.mode === before.mode && modes === before.modes && next.covered === before.covered && next.tools === before.tools && next.trouble === before.trouble && samePane(before.pane, next.pane)) return before;
      return { stage, mode: next.mode, modes, pane: next.pane, covered: next.covered, tools: next.tools, trouble: next.trouble };
    });
  }, []);
  const { stage, pane } = chrome;
  const page = stage === "page";
  const [strayed, setAway] = useState<Away | null>(null);
  const away = page ? strayed : null;
  const [pageShows, setPageShows] = useState(false);
  const covered = chrome.covered && away === null;
  const compact = useCompactBar();
  const view = useRef<ViewMenuProps | null>(null);
  const drawerRef = useRef<HTMLElement>(null);
  const drawer = useDrawer(drawerRef);
  const { beside, show, choose, uncover } = drawer;
  const open = drawer.open && away === null;
  const covers = open && !beside;
  // The form is in the drawer unless it has the stage (until that is known, too).
  const inDrawer = page || stage === "file" || stage === null;
  const tab: DrawerTab = inDrawer || drawer.tab !== "fields" ? drawer.tab : "details";

  // The page is made the first time it has the stage, then kept: hidden while the form or the document has it.
  const [paneMade, setPaneMade] = useState(false);
  if (page && pane !== null && !paneMade) setPaneMade(true);
  const arriving = useRef<FocusRequest | null>(null);
  // Browse: the page's links lead on, and a click opens no field.
  useEffect(() => channel.browse(page && chrome.mode === "browse"), [channel, page, chrome.mode]);

  const [announcement, setAnnouncement] = useState("");
  const announce = useCallback((message: string) => {
    setAnnouncement("");
    requestAnimationFrame(() => setAnnouncement(message));
  }, []);

  const [form] = useState(() => {
    const element = document.createElement("div");
    element.className = "editor-form-host";
    return element;
  });
  const stageRef = useRef<HTMLDivElement>(null);
  useLineInView(stageRef);
  const [toolsSlot, setToolsSlot] = useState<HTMLElement | null>(null);
  const documentRef = useRef<HTMLDivElement>(null);
  const fieldsRef = useRef<HTMLDivElement>(null);
  const drawerButton = useRef<HTMLButtonElement>(null);
  const [heading, setHeading] = useState<HTMLElement | null>(null);
  const [drawerHead, setDrawerHead] = useState<HTMLElement | null>(null);
  const [drawerPanels, setDrawerPanels] = useState<HTMLElement | null>(null);
  const [strip, setStrip] = useState<HTMLElement | null>(null);
  const [tipSlot, setTipSlot] = useState<HTMLElement | null>(null);
  const stripRef = useRef<HTMLDivElement>(null);
  const [stripScrolls, setStripScrolls] = useState(false);
  // A strip that scrolls is reached by the keyboard, as WCAG 2.1.1 asks of a scrollable region.
  useEffect(() => {
    const el = stripRef.current;
    if (!el) return;
    const measure = () => setStripScrolls(el.scrollHeight > el.clientHeight + 1);
    measure();
    const resize = typeof ResizeObserver === "function" ? new ResizeObserver(measure) : null;
    resize?.observe(el);
    const mutation = typeof MutationObserver === "function" ? new MutationObserver(measure) : null;
    mutation?.observe(el, { childList: true, subtree: true, characterData: true });
    return () => {
      resize?.disconnect();
      mutation?.disconnect();
    };
  }, []);
  const [file, setFile] = useState<HTMLElement | null>(null);
  const [cover, setCover] = useState<HTMLElement | null>(null);
  const [viewSlot, setViewSlot] = useState<HTMLElement | null>(null);
  const [localeSlot, setLocaleSlot] = useState<HTMLElement | null>(null);

  const showsFields = open && tab === "fields";
  useLayoutEffect(() => {
    const home = inDrawer ? fieldsRef.current : documentRef.current;
    if (!home || form.parentNode === home) return;
    const focused = moveKeepingFocus(form, home);
    // The page or the file took the stage from a form the person is typing in: they go on in the drawer.
    if (focused && inDrawer && stage !== null && !showsFields) show("fields");
  }, [stage, inDrawer, form, show, showsFields]);

  const focusTab = useCallback((which: DrawerTab) => {
    requestAnimationFrame(() => document.getElementById(tabIds(DRAWER_TABS, which).tab)?.focus());
  }, []);
  const openTab = useCallback(
    (which: DrawerTab) => {
      show(which);
      focusTab(which);
    },
    [show, focusTab],
  );
  const closeDrawer = useCallback(() => {
    choose({ open: false });
    drawerButton.current?.focus();
  }, [choose]);
  const toggleDrawer = useCallback(() => {
    if (open) return closeDrawer();
    choose({ open: true, tab });
    // Beside the stage the focus stays on the button; over it, it goes to the drawer.
    if (!beside) focusTab(tab);
  }, [open, beside, tab, choose, closeDrawer, focusTab]);
  // Closed without the button (a narrower window, another entry) while the focus was in it: back to the button.
  useLayoutEffect(() => {
    if (!open && drawerRef.current?.contains(document.activeElement)) drawerButton.current?.focus();
  }, [open]);
  useEscape(covers, closeDrawer);

  // Another entry's form replaced the last one: focus that was in the old form (gone with it) goes to the new page's
  // heading, rather than the page's body. Focus elsewhere (the page's frame, where the person navigated) stays.
  const lastKey = useRef(editorKey);
  useLayoutEffect(() => {
    if (lastKey.current === editorKey) return;
    lastKey.current = editorKey;
    uncover();
    const active = document.activeElement;
    if (active !== null && active !== document.body) return;
    const title = heading?.querySelector<HTMLElement>("h1");
    if (!title || title.closest("[inert]")) return;
    if (!title.hasAttribute("tabindex")) title.setAttribute("tabindex", "-1");
    title.focus();
  }, [editorKey, heading, uncover]);

  const value = useMemo(
    (): EditorFrame | null =>
      heading && drawerHead && drawerPanels && strip && tipSlot && file && cover
        ? { heading, form, drawerHead, drawerPanels, strip, tip: tipSlot, file, cover, channel, stage, paned: paneMade, pending, away, drawer: { ...drawer, open }, tab, openTab, toggleDrawer, closeDrawer, drawerButton, onMode, view, localeSlot, arriving, announce, setChrome }
        : null,
    // The drawer's state is a new object each time: compared by what it says.
    [heading, form, drawerHead, drawerPanels, strip, tipSlot, file, cover, channel, stage, paneMade, pending, away, open, beside, drawer.tab, show, choose, uncover, tab, openTab, toggleDrawer, closeDrawer, onMode, localeSlot, announce, setChrome],
  );
  const fieldsIds = tabIds(DRAWER_TABS, "fields");
  return (
    <TextToolsSlot element={toolsSlot}>
      <div className="editor" data-testid="entry-editor" data-mode={chrome.mode} data-stage={stage ?? undefined} data-trouble={chrome.trouble ? "true" : undefined} data-covered={covered ? "true" : undefined} data-drawer={open ? "open" : "closed"}>
        <div className="editor-main">
          <div ref={stageRef} className="editor-stage" data-testid="editor-stage" aria-busy={pending ? true : undefined} inert={covers}>
            <div className="editor-heading" ref={setHeading} />
            {stage === null ? <Loading label={t("common.loading")} /> : null}
            {/* Both always there: the form and the page change places without either being drawn again. */}
            <div className="editor-document" hidden={inDrawer || covered} ref={documentRef} />
            {pane !== null ? (
              <div className="editor-canvas" data-testid="editor-canvas" hidden={!page || covered}>
                {paneMade ? (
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
                    onAway={setAway}
                    onPage={setPageShows}
                    fields={pane.fields}
                    onEdit={pane.onEdit}
                    onPageLoad={pane.onPageLoad}
                    onRegion={pane.onRegion}
                    onOffer={pane.onOffer}
                    onShown={pane.onShown}
                    pointValues={pane.pointValues}
                    visible={page && !covers && !covered}
                    viewSlot={page && !covered && compact === null ? viewSlot : null}
                    view={view}
                    onFields={() => openTab("fields")}
                    needs={pane.needs}
                    onNeeds={pane.onNeeds}
                    needsRead={pane.needsRead}
                    reloadKey={pane.reloadKey}
                  />
                ) : null}
              </div>
            ) : null}
            <div className="editor-file" hidden={stage !== "file" || covered} ref={setFile} data-testid="editor-file" />
            <div className="editor-cover" hidden={!covered} ref={setCover} />
          </div>
          <aside ref={drawerRef} id="editor-drawer" className="editor-drawer" aria-label={t("editor.inspector")} data-testid="editor-drawer" hidden={!open}>
            <div className="editor-slot" ref={setDrawerHead} />
            <div ref={fieldsRef} className="editor-drawer-panel" role="tabpanel" id={fieldsIds.panel} aria-labelledby={fieldsIds.tab} hidden={!inDrawer || tab !== "fields"} />
            <div className="editor-slot" ref={setDrawerPanels} />
          </aside>
        </div>
        <div className="editor-strip" data-testid="editor-strip" ref={stripRef} {...(stripScrolls ? { role: "region", "aria-label": t("editor.strip"), tabIndex: 0 } : {})}>
          <div className="editor-slot" ref={setStrip} />
        </div>
        {chrome.tools && away === null && !covered ? <TextToolsStrip slot={setToolsSlot} on={stage === "file" ? null : !page ? "text" : pageShows ? "page" : null} /> : null}
        <PageComments channel={channel} mode={chrome.mode} page={page && paneMade && !covered} away={away !== null} />
        <div className="editor-slot" ref={setTipSlot} />
        <div className="visually-hidden" role="status" aria-live="polite" data-testid="announcer">
          {announcement}
        </div>
      </div>
      <BarSlot place="modes">
        {chrome.modes.length > 1 && away === null && !covered ? (
          compact === null || compact.modes ? (
            <ModeControl modes={chrome.modes} mode={chrome.mode} onChange={onMode} />
          ) : (
            <ModeToggle modes={chrome.modes} mode={chrome.mode} onChange={onMode} />
          )
        ) : null}
        <span className="bar-part" ref={setViewSlot} />
        <span className="bar-part" ref={setLocaleSlot} />
      </BarSlot>
      {value ? <EditorFrameContext.Provider value={value}>{children}</EditorFrameContext.Provider> : null}
    </TextToolsSlot>
  );
}

/** Moves an element, with the focus and the caret that are in it; whether the focus was. */
function moveKeepingFocus(element: HTMLElement, home: HTMLElement): boolean {
  const active = document.activeElement;
  const focused = active instanceof HTMLElement && element.contains(active);
  // The browser's own move, where it has one, keeps all of it.
  const moving = home as HTMLElement & { moveBefore?: (node: Node, before: Node | null) => void };
  if (typeof moving.moveBefore === "function" && element.isConnected && home.isConnected) {
    moving.moveBefore(element, null);
    return focused;
  }
  const input = active instanceof HTMLInputElement || active instanceof HTMLTextAreaElement ? { start: active.selectionStart, end: active.selectionEnd } : null;
  const selection = window.getSelection();
  const range = focused && !input && selection !== null && selection.rangeCount > 0 ? selection.getRangeAt(0).cloneRange() : null;
  home.append(element);
  if (!focused) return false;
  active.focus({ preventScroll: true });
  if (input && input.start !== null) (active as HTMLInputElement).setSelectionRange(input.start, input.end);
  if (range && element.contains(range.startContainer)) {
    selection?.removeAllRanges();
    selection?.addRange(range);
  }
  return true;
}

/** Escape closes the drawer while it lies over the stage; a menu, a dialog or an editor that takes the key for itself has it first. */
function useEscape(on: boolean, close: () => void) {
  const latest = useRef(close);
  latest.current = close;
  useEffect(() => {
    if (!on) return;
    const onKey = (event: KeyboardEvent) => {
      if (event.key !== "Escape" || event.defaultPrevented) return;
      if (event.target instanceof Element && event.target !== document.body && event.target.closest(".editor, .bar") === null) return;
      event.preventDefault();
      latest.current();
    };
    document.addEventListener("keydown", onKey);
    return () => document.removeEventListener("keydown", onKey);
  }, [on]);
}
