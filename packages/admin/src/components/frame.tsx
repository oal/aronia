// What a page tells the frame (components/Shell.tsx): its place, as the bar's steps; what it puts in the bar: its modes,
// its save state and its main action; and what it puts at the top of the panel's Site or Today tab; and the entry it shows. The elements it fills
// are the frame's own, so a page keeps its state and its handlers.
import { createContext, useContext, useEffect, useMemo, type ReactNode } from "react";
import { createPortal } from "react-dom";
import type { PanelTab } from "../model/panel.js";
import type { SectionPath } from "./sections.js";

/** From this width the panel stands beside the page; below it, it lies over the page. */
export const PANEL_BESIDE = "(min-width: 1180px)";

/** The pages a step or a tab leads to: a section, or a section's own page. */
export type PagePath =
  | SectionPath
  | "/people/connections"
  | "/settings/passkeys"
  | "/settings/connections"
  | "/statistics/pages"
  | "/statistics/searches"
  | "/statistics/missing"
  | "/statistics/sources"
  | "/system/webhooks"
  | "/system/jobs"
  | "/system/handlers"
  | "/system/events"
  | "/system/sites";

/** A step of the bar's address: a page of the admin to go back to, a page of an extension's section, or the page itself. */
export interface AdminCrumb {
  label: string;
  to?: PagePath | undefined;
  /** The filters the page is gone back to with. */
  search?: Readonly<Record<string, unknown>> | undefined;
  section?: undefined;
  path?: undefined;
}

/** A step inside an extension's section, linked to `path` and `search` there. */
export interface SectionCrumb {
  label: string;
  section: string;
  path: readonly string[];
  search?: Readonly<Record<string, string>> | undefined;
  to?: undefined;
}

export type Crumb = AdminCrumb | SectionCrumb;

/** The bar's places for a page: its modes after the address, its save state beside where edits go, and its main action at the end. */
export type BarPlace = "modes" | "state" | "action";

/** The panel's places for a page: the top of a tab, on Site under Find. */
export type PanelPlace = "site" | "today";

/** The frame's elements a page fills (null until the frame is drawn, and on a page without it). */
export type Slots = Readonly<Record<BarPlace | PanelPlace, HTMLElement | null>>;

export const NO_SLOTS: Slots = { modes: null, state: null, action: null, site: null, today: null };

/**
 * The entry on the stage, as its page tells the frame: the panel marks it, in the tree or by its type, and reads its row
 * again when its status or its saved title changes.
 */
export interface Staged {
  id: string;
  type: string;
  site: string | null;
  locale: string | null;
  status: string;
  /** Its title as last saved. */
  title: string | null;
}

/** The panel as a page may use it: a page whose own content is in a tab shows that tab while it is there. */
export interface PagePanel {
  /** The tab shown, or null while the panel is closed. */
  shown: PanelTab | null;
  /** Shows a tab for as long as the page wants it (null: the person's own again). What the person chose is not forgotten. */
  lend: (tab: PanelTab | null) => void;
  /** Opens the panel at a tab, with the focus on `target` (an element's id), else on the tab. */
  show: (tab: PanelTab, target?: string) => void;
  /** Closes the panel, leaving the focus alone. */
  close: () => void;
  /** Whether the page's own content has the Site tab, in the place of the site's pages. */
  taken: boolean;
  take: (taken: boolean) => void;
  /** Something in the panel was picked: over the page, the panel makes way for it. */
  picked: () => void;
  /** How many times Clear filters was pressed, so a search with a write still pending drops it. */
  cleared: number;
  /** Says that a list's filters were cleared, from either Clear filters button. */
  clearFilters: () => void;
}

const NO_PANEL: PagePanel = { shown: null, lend: () => {}, show: () => {}, close: () => {}, taken: false, take: () => {}, picked: () => {}, cleared: 0, clearFilters: () => {} };

/** How the bar lays itself out, by how much text fits in it (Bar.tsx). */
export type BarSize = "wide" | "medium" | "rows" | "small" | "phone" | "narrow" | "tight";

export interface ShellControls {
  barSize: BarSize;
  /** The entry on the stage, with its title as its form has it (null as it leaves). */
  setStaged: (staged: Staged | null) => void;
  setStagedTitle: (title: string | null) => void;
  /** The page's breadcrumbs (null: the section's name). */
  setCrumbs: (crumbs: readonly Crumb[] | null) => void;
  /** The page has nothing that goes to a draft (a DocumentPage): the bar doesn't say where edits go. */
  setPlain: (plain: boolean) => void;
  slots: Slots;
  panel: PagePanel;
  /** Finds these words everywhere: Find takes them, with the focus. */
  findText: (text: string) => void;
  /** Back from confirming who they are with nothing kept to go on with: the frame says that nothing was done. */
  lapsed: () => void;
}

export const ShellContext = createContext<ShellControls>({ barSize: "wide", setStaged: () => {}, setStagedTitle: () => {}, setCrumbs: () => {}, setPlain: () => {}, slots: NO_SLOTS, panel: NO_PANEL, findText: () => {}, lapsed: () => {} });

/** The entry on the stage, and apart from it its title, which changes with every keystroke: only what shows it is drawn again. */
export const StagedContext = createContext<Staged | null>(null);
export const StagedTitleContext = createContext<string | null>(null);

export function useStaged(): Staged | null {
  return useContext(StagedContext);
}

export function useStagedTitle(): string | null {
  return useContext(StagedTitleContext);
}

/** Tells the frame which entry the calling page shows, with its title as the form has it; null while it shows none. */
export function useOnStage(staged: Staged | null, title: string | null) {
  const { setStaged, setStagedTitle } = useContext(ShellContext);
  const key = JSON.stringify(staged);
  useEffect(() => {
    setStaged(JSON.parse(key) as Staged | null);
  }, [key, setStaged]);
  useEffect(() => setStagedTitle(title), [title, setStagedTitle]);
  useEffect(
    () => () => {
      setStaged(null);
      setStagedTitle(null);
    },
    [setStaged, setStagedTitle],
  );
}

/** The bar's steps for the calling page; the last is the page itself. */
export function useBreadcrumbs(crumbs: readonly Crumb[]) {
  const { setCrumbs } = useContext(ShellContext);
  const key = JSON.stringify(crumbs);
  useEffect(() => {
    setCrumbs(JSON.parse(key) as Crumb[]);
    return () => setCrumbs(null);
  }, [key, setCrumbs]);
}

/**
 * Draws a page's modes, its save state or its main action in the bar while the page shows: `<BarSlot place="action">…</BarSlot>`.
 * One main action at most. The save state is an icon and a word, `<span className="bar-state">`: a phone shows the icon
 * alone. Nothing is drawn where there is no bar.
 */
export function BarSlot({ place, children }: { place: BarPlace; children: ReactNode }) {
  const slot = useContext(ShellContext).slots[place];
  return slot ? createPortal(children, slot) : null;
}

/**
 * Draws a page's own content at the top of the panel's Site (under Find) or Today tab while the page shows: `<PanelSlot place="today">…</PanelSlot>`.
 * It is there whether or not the tab is the one shown. Nothing is drawn where there is no panel.
 */
export function PanelSlot({ place, children }: { place: PanelPlace; children: ReactNode }) {
  const slot = useContext(ShellContext).slots[place];
  return slot ? createPortal(children, slot) : null;
}

/**
 * A phone's bar, or null where there is more room: one line with the page's name, one main action and the rest in its "…"
 * menu. `modes` says whether the page's modes fit in it as one control (a phone on its side), or as one button.
 */
export function useCompactBar(): { modes: boolean } | null {
  const { barSize } = useContext(ShellContext);
  const compact = barSize !== "wide" && barSize !== "medium" && barSize !== "rows";
  return useMemo(() => (compact ? { modes: barSize === "small" } : null), [compact, barSize]);
}

/** The frame's panel, with `tab` shown for as long as the calling page is there (over the page it stays closed until it is opened). */
export function useLentPanel(tab: PanelTab): PagePanel {
  const { panel } = useContext(ShellContext);
  const { lend } = panel;
  useEffect(() => {
    lend(tab);
    return () => lend(null);
  }, [tab, lend]);
  return panel;
}

/** The window's lower edge for something that floats over the page: the bar's top, or the window's own without a bar. */
export function stageBottom(): number {
  const bar = document.querySelector(".bar")?.getBoundingClientRect();
  return bar && bar.height > 0 ? Math.min(bar.top, window.innerHeight) : window.innerHeight;
}
