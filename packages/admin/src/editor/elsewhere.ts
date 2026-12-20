// What write mode offers the `/` menu beyond the field the caret is in (docs/spec/13-admin.md#write-mode): the entry's
// other places (each other component list's types, an empty single component, a picture's place) and its grouped
// reference fields (their chips), each saying where it lands. Choosing one goes there; the place the person came from is
// kept, so "Back to where you were" (Escape) returns the caret to the exact spot. Outside write mode there is none.
import { createContext, useContext, type ReactNode } from "react";

/** Where the person was: the field's path, and how to put the caret back exactly there. */
export interface Origin {
  path: string;
  restore: () => void;
}

/** A place elsewhere in the entry the menu can go to. */
export interface ElsewhereItem {
  id: string;
  icon: ReactNode;
  label: string;
  hint: string | null;
  /** The field (or group) it lands in. */
  to: string;
  keywords: string;
}

export interface Elsewhere {
  /** The heading the items are listed under ("Elsewhere in this article"). */
  heading: string;
  /** The places other than the field at `path` (and anything inside it). */
  items: (path: string) => ElsewhereItem[];
  /** Goes to an item's place, remembering where the person was. */
  go: (item: ElsewhereItem, from: Origin) => void;
}

export const ElsewhereContext = createContext<Elsewhere | null>(null);

export function useElsewhere(): Elsewhere | null {
  return useContext(ElsewhereContext);
}

/** Whether a path is a field or anything inside it. */
export function within(path: string, field: string): boolean {
  return path === field || path.startsWith(`${field}.`) || path.startsWith(`${field}[`);
}
