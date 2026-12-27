// What a page tells the frame (components/Shell.tsx): its place, as the bar's steps, and what it puts in the bar: its
// modes and its main action. The elements it fills are the bar's own, so a page keeps its state and its handlers.
import { createContext, useContext, useEffect, type ReactNode } from "react";
import { createPortal } from "react-dom";
import type { SectionPath } from "./sections.js";

/** A step of the bar's address: a section to go back to, or (the last) the page itself. */
export interface Crumb {
  label: string;
  to?: SectionPath | undefined;
}

/** The bar's places for a page: its modes after the address, and its main action at the end. */
export type BarPlace = "modes" | "action";

export interface ShellControls {
  /** The page's breadcrumbs (null: the section's name). */
  setCrumbs: (crumbs: readonly Crumb[] | null) => void;
  /** The bar's elements a page fills (null until the bar is drawn, and on a page without the frame). */
  slots: Readonly<Record<BarPlace, HTMLElement | null>>;
}

export const ShellContext = createContext<ShellControls>({ setCrumbs: () => {}, slots: { modes: null, action: null } });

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
 * Draws a page's modes or its main action in the bar while the page shows: `<BarSlot place="action">…</BarSlot>`. One
 * main action at most. Nothing is drawn where there is no bar.
 */
export function BarSlot({ place, children }: { place: BarPlace; children: ReactNode }) {
  const slot = useContext(ShellContext).slots[place];
  return slot ? createPortal(children, slot) : null;
}

/** The window's lower edge for something that floats over the page: the bar's top, or the window's own without a bar. */
export function stageBottom(): number {
  const bar = document.querySelector(".bar")?.getBoundingClientRect();
  return bar && bar.height > 0 ? Math.min(bar.top, window.innerHeight) : window.innerHeight;
}
