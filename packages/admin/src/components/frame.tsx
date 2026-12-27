// What a page tells the frame (components/Shell.tsx): its place, as the bar's steps; what it puts in the bar: its modes,
// its save state and its main action; and what it puts at the top of the panel's Site or Today tab. The elements it fills
// are the frame's own, so a page keeps its state and its handlers.
import { createContext, useContext, useEffect, type ReactNode } from "react";
import { createPortal } from "react-dom";
import type { SectionPath } from "./sections.js";

/** A step of the bar's address: a section to go back to, or (the last) the page itself. */
export interface Crumb {
  label: string;
  to?: SectionPath | undefined;
}

/** The bar's places for a page: its modes after the address, its save state beside where edits go, and its main action at the end. */
export type BarPlace = "modes" | "state" | "action";

/** The panel's places for a page: the top of a tab. */
export type PanelPlace = "site" | "today";

/** The frame's elements a page fills (null until the frame is drawn, and on a page without it). */
export type Slots = Readonly<Record<BarPlace | PanelPlace, HTMLElement | null>>;

export const NO_SLOTS: Slots = { modes: null, state: null, action: null, site: null, today: null };

export interface ShellControls {
  /** The page's breadcrumbs (null: the section's name). */
  setCrumbs: (crumbs: readonly Crumb[] | null) => void;
  slots: Slots;
}

export const ShellContext = createContext<ShellControls>({ setCrumbs: () => {}, slots: NO_SLOTS });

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
 * Draws a page's own content at the top of the panel's Site or Today tab while the page shows: `<PanelSlot place="today">…</PanelSlot>`.
 * It is there whether or not the tab is the one shown. Nothing is drawn where there is no panel.
 */
export function PanelSlot({ place, children }: { place: PanelPlace; children: ReactNode }) {
  const slot = useContext(ShellContext).slots[place];
  return slot ? createPortal(children, slot) : null;
}

/** The window's lower edge for something that floats over the page: the bar's top, or the window's own without a bar. */
export function stageBottom(): number {
  const bar = document.querySelector(".bar")?.getBoundingClientRect();
  return bar && bar.height > 0 ? Math.min(bar.top, window.innerHeight) : window.innerHeight;
}
