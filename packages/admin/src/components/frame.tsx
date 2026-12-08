// What a page tells the frame (components/Shell.tsx): its breadcrumbs, and whether the sidebar folds to its icon rail.
import { createContext, useContext, useEffect } from "react";
import type { SectionPath } from "./sections.js";

/** A step of the top line's breadcrumbs: a section to go back to, or (the last) the page itself. */
export interface Crumb {
  label: string;
  to?: SectionPath | undefined;
}

export interface ShellControls {
  /** Folds the sidebar to its icon rail while the caller is mounted (returns what unfolds it). */
  foldRail: () => () => void;
  /** The page's breadcrumbs (null: the section's name). */
  setCrumbs: (crumbs: readonly Crumb[] | null) => void;
}

export const ShellContext = createContext<ShellControls>({ foldRail: () => () => {}, setCrumbs: () => {} });

/** Folds the sidebar to its icon rail while the calling page is mounted (the entry editor's Canvas layout, M16-C). */
export function useFoldedRail(folded = true) {
  const { foldRail } = useContext(ShellContext);
  useEffect(() => (folded ? foldRail() : undefined), [folded, foldRail]);
}

/** The top line's breadcrumbs for the calling page; the last is the page itself. */
export function useBreadcrumbs(crumbs: readonly Crumb[]) {
  const { setCrumbs } = useContext(ShellContext);
  const key = JSON.stringify(crumbs);
  useEffect(() => {
    setCrumbs(JSON.parse(key) as Crumb[]);
    return () => setCrumbs(null);
  }, [key, setCrumbs]);
}

